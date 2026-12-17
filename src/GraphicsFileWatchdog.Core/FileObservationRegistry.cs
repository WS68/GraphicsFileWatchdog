using System.Collections.Concurrent;

namespace GraphicsFileWatchdog.Core;

public interface IMonotonicClock
{
    TimeSpan Elapsed { get; }
}

public sealed record FileState(DateTimeOffset LastWriteUtc, long Revision, TimeSpan ObservedAt);

public sealed record FileCommand(
    string Path,
    long Revision,
    DateTimeOffset CreatedUtc,
    TimeSpan CreatedAt,
    TimeSpan EligibleAt);

public interface IObservationCommandQueue
{
    bool IsEmpty { get; }
    void Enqueue(FileCommand command);
    bool TryDequeue(out FileCommand? command);
}

internal sealed class ConcurrentObservationCommandQueue : IObservationCommandQueue
{
    private readonly ConcurrentQueue<FileCommand> _commands = new();
    public bool IsEmpty => _commands.IsEmpty;
    public void Enqueue(FileCommand command) => _commands.Enqueue(command);
    public bool TryDequeue(out FileCommand? command) => _commands.TryDequeue(out command);
}

public sealed class FileObservationRegistry
{
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, FileState> _states;
    private readonly IObservationCommandQueue _commands;
    private readonly object _publicationGate = new();
    private readonly IClock _utcClock;
    private readonly IMonotonicClock _monotonicClock;
    private long _revision;
    private bool _shutdown;
    private bool _recheckRequested;
    private TaskCompletionSource<bool> _available = NewSignal();

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FileObservationRegistry(IClock utcClock, IMonotonicClock monotonicClock, StringComparer? pathComparer = null)
        : this(utcClock, monotonicClock, pathComparer, new ConcurrentObservationCommandQueue()) { }

    public FileObservationRegistry(IClock utcClock, IMonotonicClock monotonicClock, StringComparer? pathComparer,
        IObservationCommandQueue commands)
    {
        _utcClock = utcClock ?? throw new ArgumentNullException(nameof(utcClock));
        _monotonicClock = monotonicClock ?? throw new ArgumentNullException(nameof(monotonicClock));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _states = new ConcurrentDictionary<string, FileState>(pathComparer ?? StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyDictionary<string, FileState> States => _states;
    public bool IsShutdown { get { lock (_publicationGate) return _shutdown; } }

    /// <summary>Captures the revisions visible when a recovery traversal begins.</summary>
    public IReadOnlyDictionary<string, long> CaptureRevisions()
    {
        lock (_publicationGate)
            return _states.ToDictionary(pair => pair.Key, pair => pair.Value.Revision, _states.Comparer);
    }

    public bool TryDequeue(out FileCommand? command) => _commands.TryDequeue(out command);

    /// <summary>Requests that the consumer recheck an empty queue, including when it is already waiting.</summary>
    public void RequestQueueRecheck()
    {
        lock (_publicationGate)
        {
            if (_shutdown) return;
            _recheckRequested = true;
            _available.TrySetResult(true);
        }
    }

    /// <summary>Waits until work is available or shutdown begins. The signal is level-triggered, not a dequeue permit.</summary>
    public async Task<bool> WaitForWorkAsync(CancellationToken cancellationToken, Action? waitingAtEmptyQueue = null)
    {
        Task signal;
        lock (_publicationGate)
        {
            if (_shutdown) return false;
            if (_recheckRequested)
            {
                _recheckRequested = false;
                return true;
            }
            if (!_commands.IsEmpty) return true;
            _available = NewSignal();
            signal = _available.Task;
            waitingAtEmptyQueue?.Invoke();
        }
        await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_publicationGate) return !_shutdown;
    }

    /// <summary>Discards queued work after shutdown has rejected all further registrations.</summary>
    public int DiscardPendingCommands()
    {
        lock (_publicationGate)
        {
            _shutdown = true;
            _available.TrySetResult(false);
            var discarded = 0;
            while (_commands.TryDequeue(out _)) discarded++;
            _states.Clear();
            return discarded;
        }
    }

    public bool Register(string normalizedPath, DateTimeOffset lastWriteTime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPath);
        lock (_publicationGate)
        {
            if (_shutdown)
                return false;

            var observedUtc = _utcClock.Now.ToUniversalTime();
            var lastWriteUtc = lastWriteTime.ToUniversalTime();
            if (lastWriteUtc > observedUtc)
                lastWriteUtc = observedUtc;

            var revision = checked(++_revision);
            var observedAt = _monotonicClock.Elapsed;
            var state = new FileState(lastWriteUtc, revision, observedAt);
            var command = new FileCommand(normalizedPath, revision, observedUtc, observedAt, observedAt + Debounce);
            var hadPreviousState = _states.TryGetValue(normalizedPath, out var previousState);
            _states[normalizedPath] = state;
            try
            {
                _commands.Enqueue(command);
                _available.TrySetResult(true);
                return true;
            }
            catch (Exception exception)
            {
                if (hadPreviousState)
                    _states[normalizedPath] = previousState!;
                else
                    _states.TryRemove(new KeyValuePair<string, FileState>(normalizedPath, state));
                throw new InvalidOperationException("The observation queue rejected a command during normal operation.", exception);
            }
        }
    }

    public bool IsFresh(FileCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_publicationGate)
            return !_shutdown && _states.TryGetValue(command.Path, out var state) && state.Revision == command.Revision;
    }

    public bool TryClaim(FileCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_publicationGate)
            return !_shutdown && _states.TryGetValue(command.Path, out var state) && state.Revision == command.Revision;
    }

    public bool TryRemove(string normalizedPath, long revision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPath);
        lock (_publicationGate)
        {
            if (!_states.TryGetValue(normalizedPath, out var state) || state.Revision != revision)
                return false;
            return _states.TryRemove(new KeyValuePair<string, FileState>(normalizedPath, state));
        }
    }

    public int RemovePathOrSubtree(string normalizedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPath);
        lock (_publicationGate)
        {
            var matches = _states.Keys.Where(path => IsSameOrDescendant(path, normalizedPath)).ToArray();
            var removed = 0;
            foreach (var path in matches)
                if (_states.TryRemove(path, out _)) removed++;
            return removed;
        }
    }

    public bool TryPublishLockRetry(FileCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_publicationGate)
        {
            if (_shutdown || !_states.TryGetValue(command.Path, out var state) || state.Revision != command.Revision)
                return false;
            var nowUtc = _utcClock.Now.ToUniversalTime();
            var now = _monotonicClock.Elapsed;
            var retry = new FileCommand(command.Path, command.Revision, nowUtc, now, now + Debounce);
            try
            {
                _commands.Enqueue(retry);
                _available.TrySetResult(true);
                return true;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("The observation queue rejected a lock-retry command during normal operation.", exception);
            }
        }
    }

    private static bool IsSameOrDescendant(string path, string root)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(path, root)) return true;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        if (root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)) return true;
        return path.Length > root.Length && (path[root.Length] == Path.DirectorySeparatorChar || path[root.Length] == Path.AltDirectorySeparatorChar);
    }

    public void BeginShutdown()
    {
        lock (_publicationGate)
        {
            _shutdown = true;
            _available.TrySetResult(false);
        }
    }
}
