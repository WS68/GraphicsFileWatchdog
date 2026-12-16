namespace GraphicsFileWatchdog.Core;

/// <summary>Owns the recursive filesystem subscription and routes callbacks into the notification pipeline.</summary>
public sealed class RecursiveFileWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string, FileSystemWatcher> _watcherFactory;
    private readonly IWatcherErrorAdapter _errorAdapter;
    private FileSystemWatcher? _watcher;
    private readonly FileNotificationProcessor _notifications;
    private readonly ScanRequestProducer _scans;
    private readonly Action<string> _diagnostic;
    private readonly Action? _notificationsEnabled;
    private readonly Action? _startupScanRequested;
    private bool _started;
    private volatile bool _disposed;
    private bool _recovering;
    private int _failed;
    private readonly Action? _recoveryStarted;
    private readonly Action? _shutdownStarted;

    public RecursiveFileWatcher(string root, FileNotificationProcessor notifications,
        ScanRequestProducer scans, Action<string> diagnostic, Action? notificationsEnabled = null,
        Action? startupScanRequested = null, Func<string, FileSystemWatcher>? watcherFactory = null,
        Action? recoveryStarted = null, IWatcherErrorAdapter? errorAdapter = null,
        Action? shutdownStarted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _scans = scans ?? throw new ArgumentNullException(nameof(scans));
        _diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
        _notificationsEnabled = notificationsEnabled;
        _startupScanRequested = startupScanRequested;
        _watcherFactory = watcherFactory ?? (path => new FileSystemWatcher(path));
        _errorAdapter = errorAdapter ?? new SystemWatcherErrorAdapter();
        _recoveryStarted = recoveryStarted;
        _shutdownStarted = shutdownStarted;
        Root = Path.GetFullPath(root);
        _scans.Completion.ContinueWith(task =>
        {
            if (task.IsFaulted) Fail("Discovery worker failed", task.Exception?.GetBaseException());
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public string Root { get; }
    public bool IsMonitoringFailed => Volatile.Read(ref _failed) != 0;
    public event Action<string>? MonitoringFailed;

    /// <summary>Enables recursive notifications before queuing the initial scan.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            try
            {
                _watcher = CreateWatcher();
                _watcher.EnableRaisingEvents = true;
                _started = true;
                _notificationsEnabled?.Invoke();
                _scans.RequestStartupScan();
                _startupScanRequested?.Invoke();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                DisposeWatcher();
                Fail("Unable to start filesystem monitoring", exception);
            }
        }
    }

    private void OnCreated(object sender, FileSystemEventArgs e) => Process(FileNotificationKind.Created, e.FullPath);
    private void OnChanged(object sender, FileSystemEventArgs e) => Process(FileNotificationKind.Changed, e.FullPath);
    private void OnDeleted(object sender, FileSystemEventArgs e) => Process(FileNotificationKind.Deleted, e.FullPath);
    private void OnRenamed(object sender, RenamedEventArgs e) => Process(FileNotificationKind.Renamed, e.FullPath, e.OldFullPath);

    private void Process(FileNotificationKind kind, string path, string? oldPath = null)
    {
        lock (_gate)
        {
            if (_disposed || IsMonitoringFailed) return;
            try { _notifications.Process(kind, path, oldPath); }
            catch (Exception exception) { Fail("Filesystem notification could not be processed", exception); }
        }
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || _recovering || IsMonitoringFailed || !ReferenceEquals(sender, _watcher)) return;
            _recovering = true;
            try { _recoveryStarted?.Invoke(); } catch { }
            var old = _watcher;
            try
            {
                if (old is not null)
                {
                    _watcher = null;
                    try { old.EnableRaisingEvents = false; } finally { old.Dispose(); }
                }
                if (_disposed) return;
                var replacement = CreateWatcher();
                if (_disposed) { replacement.Dispose(); return; }
                _watcher = replacement;
                replacement.EnableRaisingEvents = true;
                _started = true;
                _scans.RequestRecoveryScan();
                try { _diagnostic($"Filesystem monitoring error; watch re-established and full recovery scan requested: {e.GetException().Message}"); } catch { }
            }
            catch (Exception exception)
            {
                if (_watcher is not null)
                {
                    try { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); } catch { }
                    _watcher = null;
                }
                if (!_disposed)
                {
                    _recovering = false;
                    Fail("Monitoring failed: unable to re-establish filesystem watch", exception);
                }
            }
            finally { if (!IsMonitoringFailed) _recovering = false; }
        }
    }

    private FileSystemWatcher CreateWatcher()
    {
        var watcher = _watcherFactory(Root);
        watcher.IncludeSubdirectories = true;
        watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
        watcher.EnableRaisingEvents = false;
        watcher.Created += OnCreated;
        watcher.Changed += OnChanged;
        watcher.Deleted += OnDeleted;
        watcher.Renamed += OnRenamed;
        _errorAdapter.Attach(watcher, OnError);
        return watcher;
    }

    private void DisposeWatcher()
    {
        var watcher = _watcher;
        _watcher = null;
        if (watcher is null) return;
        try { watcher.EnableRaisingEvents = false; } finally { watcher.Dispose(); }
    }

    private void Fail(string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (IsMonitoringFailed) return;
        }
        if (Interlocked.Exchange(ref _failed, 1) != 0) return;
        var text = exception is null ? message : $"{message}: {exception.Message}";
        try { _diagnostic(text); } catch { /* Diagnostics must not escape a filesystem callback. */ }
        try { MonitoringFailed?.Invoke(text); } catch { /* Observers cannot destabilize watcher callbacks. */ }
        lock (_gate) _recovering = false;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _shutdownStarted?.Invoke(); } catch { }
        lock (_gate)
        {
            DisposeWatcher();
        }
    }
}
