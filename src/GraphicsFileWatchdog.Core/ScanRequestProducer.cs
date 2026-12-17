namespace GraphicsFileWatchdog.Core;

/// <summary>Serializes startup and subtree scans while accepting requests without waiting for traversal.</summary>
public sealed class ScanRequestProducer : IAsyncDisposable
{
    private readonly string _root;
    private readonly Func<string?, CancellationToken, Task<FileTreeScanResult>> _scanAsync;
    private readonly Func<CancellationToken, Task<FileTreeScanResult>>? _recoveryAsync;
    private readonly CancellationTokenSource _cancellation;
    private readonly SemaphoreSlim _available = new(0);
    private readonly object _gate = new();
    private readonly List<ScanRequest> _pending = [];
    private readonly Task _completion;
    private ScanRequest? _active;
    private bool _hasActive;
    private bool _accepting = true;
    private int _disposed;

    public ScanRequestProducer(FileTreeScanner scanner, string root, CancellationToken cancellationToken = default)
        : this((scanner ?? throw new ArgumentNullException(nameof(scanner))).ScanAsync, root, cancellationToken)
    {
        _recoveryAsync = scanner.RecoverAsync;
    }

    internal ScanRequestProducer(Func<string?, CancellationToken, Task<FileTreeScanResult>> scanAsync, string root, CancellationToken cancellationToken = default)
    {
        _scanAsync = scanAsync ?? throw new ArgumentNullException(nameof(scanAsync));
        _root = Path.GetFullPath(root ?? throw new ArgumentNullException(nameof(root)));
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _completion = Task.Run(RunAsync);
    }

    public Task Completion => _completion;

    public event Action? StartupScanCompleted;

    private sealed record ScanRequest(string? Path, bool Recovery = false);

    public bool RequestStartupScan() => Enqueue(new ScanRequest(null));

    public bool RequestRecoveryScan() => _recoveryAsync is not null && Enqueue(new ScanRequest(null, true));

    public bool RequestSubtreeScan(string subtree) => Enqueue(new ScanRequest(Path.GetFullPath(subtree ?? throw new ArgumentNullException(nameof(subtree)))));

    private bool Enqueue(ScanRequest request)
    {
        lock (_gate)
        {
            if (!_accepting || _cancellation.IsCancellationRequested)
                return false;
            var path = request.Path;
            if (path is not null && !IsSameOrDescendant(path, _root))
                throw new ArgumentException("The scan path must be the watched root or a descendant.", nameof(path));

            // An active subtree cannot cover a newly requested descendant: traversal may have passed it already.
            if (_hasActive && EqualsPath(_active!.Path, path) && (_active.Recovery || !request.Recovery))
                return false;
            var covered = _pending.FindIndex(existing => Covers(existing.Path, path));
            if (covered >= 0)
            {
                if (!request.Recovery || _pending[covered].Recovery)
                    return false;
                _pending[covered] = request;
                return true;
            }
            _pending.RemoveAll(existing => Covers(path, existing.Path));
            _pending.Add(request);
            _available.Release();
            return true;
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await _available.WaitAsync(_cancellation.Token).ConfigureAwait(false);
                ScanRequest request;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                        continue; // Semaphore permits for requests subsumed by a broader pending scan.
                    request = _pending[0];
                    _pending.RemoveAt(0);
                    _active = request;
                    _hasActive = true;
                }

                try
                {
                    if (request.Recovery) await _recoveryAsync!(_cancellation.Token).ConfigureAwait(false);
                    else
                    {
                        await _scanAsync(request.Path, _cancellation.Token).ConfigureAwait(false);
                        if (request.Path is null && !_cancellation.IsCancellationRequested)
                            StartupScanCompleted?.Invoke();
                    }
                }
                finally { lock (_gate) { _active = null; _hasActive = false; } }
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            lock (_gate) { _accepting = false; _pending.Clear(); }
        }
        catch
        {
            lock (_gate) { _accepting = false; _pending.Clear(); }
            throw;
        }
    }

    private bool Covers(string? parent, string? child) => parent is null ||
        child is not null && IsSameOrDescendant(child, parent);

    private static bool EqualsPath(string? left, string? right) => left is null || right is null
        ? left is null && right is null
        : string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparison);

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsSameOrDescendant(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _completion.ConfigureAwait(false);
            return;
        }
        lock (_gate) _accepting = false;
        _cancellation.Cancel();
        try { await _completion.ConfigureAwait(false); }
        finally
        {
            _available.Dispose();
            _cancellation.Dispose();
        }
    }
}
