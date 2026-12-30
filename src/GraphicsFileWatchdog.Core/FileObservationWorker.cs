namespace GraphicsFileWatchdog.Core;

public interface IMonotonicDelay
{
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public sealed class SystemMonotonicDelay : IMonotonicDelay
{
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}

public sealed class FileObservationWorker
{
    private readonly FileObservationRegistry _registry;
    private readonly IMonotonicClock _clock;
    private readonly IMonotonicDelay _delay;
    private readonly Func<FileCommand, CancellationToken, Task> _handleReadyInput;
    private readonly Func<CancellationToken, Task<bool>> _waitForWork;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public event Action? IdleQueue;

    public FileObservationWorker(
        FileObservationRegistry registry,
        IMonotonicClock clock,
        IMonotonicDelay delay,
        Func<FileCommand, CancellationToken, Task> handleReadyInput,
        Func<CancellationToken, Task<bool>>? waitForWork = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _handleReadyInput = handleReadyInput ?? throw new ArgumentNullException(nameof(handleReadyInput));
        _waitForWork = waitForWork ?? (token => registry.WaitForWorkAsync(token));
    }

    public async Task RunAsync(CancellationToken cancellationToken)
        => await RunCoreAsync(cancellationToken, persistent: false).ConfigureAwait(false);

    public async Task RunPersistentAsync(CancellationToken cancellationToken)
        => await RunCoreAsync(cancellationToken, persistent: true).ConfigureAwait(false);

    private async Task RunCoreAsync(CancellationToken cancellationToken, bool persistent)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!_registry.TryDequeue(out var command))
                {
                    IdleQueue?.Invoke();
                    if (!persistent || !await _waitForWork(cancellationToken).ConfigureAwait(false)) break;
                    continue;
                }
                var item = command!;
                if (!_registry.IsFresh(item))
                    continue;

                var remaining = item.EligibleAt - _clock.Elapsed;
                if (remaining > TimeSpan.Zero)
                    await _delay.DelayAsync(remaining, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                if (!_registry.IsFresh(item))
                    continue;

                await _handleReadyInput(item, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _runGate.Release();
        }
    }
}

/// <summary>Per-file readiness, retry, preparation, execution, and revision-conditional cleanup.</summary>
public sealed class FileCommandProcessor
{
    private readonly FileObservationRegistry _registry;
    private readonly IFileSystem _fileSystem;
    private readonly IExclusiveFileProbe _probe;
    private readonly IProcessRunner _runner;
    private readonly IConverterConfigurationProvider _configuration;
    private readonly string _launchDirectory;
    private readonly string _applicationDirectory;
    private readonly ILogSink _log;
    private readonly HashSet<(string Path, long Revision)> _waiting = [];

    public FileCommandProcessor(FileObservationRegistry registry, IFileSystem fileSystem, IExclusiveFileProbe probe,
        IProcessRunner runner, ConverterConfiguration configuration, string launchDirectory,
        string applicationDirectory, ILogSink log)
        : this(registry, fileSystem, probe, runner,
            new FixedConverterConfigurationProvider(configuration ?? throw new ArgumentNullException(nameof(configuration))),
            launchDirectory, applicationDirectory, log)
    {
    }

    public FileCommandProcessor(FileObservationRegistry registry, IFileSystem fileSystem, IExclusiveFileProbe probe,
        IProcessRunner runner, IConverterConfigurationProvider configuration, string launchDirectory,
        string applicationDirectory, ILogSink log)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _launchDirectory = launchDirectory ?? throw new ArgumentNullException(nameof(launchDirectory));
        _applicationDirectory = applicationDirectory ?? throw new ArgumentNullException(nameof(applicationDirectory));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task HandleAsync(FileCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_registry.IsFresh(command)) return;
        if (!_fileSystem.FileExists(command.Path))
        {
            _registry.TryRemove(command.Path, command.Revision);
            return;
        }
        if (!_configuration.TryResolveForFile(command.Path, out var configuration) || configuration is null ||
            !configuration.TryGetConverterForFile(command.Path, out _))
        {
            _registry.TryRemove(command.Path, command.Revision);
            return;
        }
        var converterConfiguration = configuration;

        var result = _probe.Probe(command.Path);
        if (result == ExclusiveProbeResult.Missing)
        {
            _registry.TryRemove(command.Path, command.Revision);
            return;
        }
        if (result == ExclusiveProbeResult.SharingViolation)
        {
            if (_registry.IsFresh(command) && _registry.TryPublishLockRetry(command) && _waiting.Add((command.Path, command.Revision)))
                _log.Write($"Waiting for exclusive access to '{command.Path}'.");
            return;
        }

        var waitingKey = (command.Path, command.Revision);
        if (result == ExclusiveProbeResult.Available)
        {
            if (_waiting.Remove(waitingKey)) _log.Write($"Exclusive access recovered for '{command.Path}'.");
        }
        else
        {
            _registry.TryRemove(command.Path, command.Revision);
            _log.Write($"Preparation failed for '{command.Path}' (exclusive probe): {result}.");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_registry.IsFresh(command) || !_registry.TryClaim(command)) return;
        _log.Write($"Converting {command.Path}...");
        PreparedProcessCommand prepared;
        try
        {
            prepared = converterConfiguration.PrepareProcessForFile(command.Path, _launchDirectory, _applicationDirectory);
            var extension = Path.GetExtension(prepared.Executable);
            if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
                prepared = WindowsScriptCommandBuilder.Prepare(prepared);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log.Write($"Preparation failed for '{command.Path}' (arguments): {exception.Message}");
            _registry.TryRemove(command.Path, command.Revision);
            return;
        }

        try
        {
            var processResult = await _runner.RunAsync(prepared.Executable, prepared.Arguments, _applicationDirectory, cancellationToken, prepared.Utf8Errors).ConfigureAwait(false);
            _log.Write(processResult.ExitCode == 0 ? "Converted" : $"Failed {processResult.ExitCode}");
            if (processResult.ExitCode != 0)
            {
                if (processResult.StandardError.Length != 0) _log.Write(processResult.StandardError.TrimEnd('\r', '\n'));
                if (processResult.ErrorTruncated) _log.Write("Converter standard error was truncated.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (ProcessTerminationException exception)
        {
            _log.Write($"Process termination failed for '{command.Path}': {exception.Message}");
        }
        catch (Exception exception)
        {
            _log.Write($"Preparation failed for '{command.Path}' (process launch): {exception.Message}");
        }
        finally
        {
            _registry.TryRemove(command.Path, command.Revision);
        }
    }
}
