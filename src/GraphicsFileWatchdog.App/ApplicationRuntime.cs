using GraphicsFileWatchdog.Core;

namespace GraphicsFileWatchdog.App;

/// <summary>Composes the platform-independent monitoring pipeline for one validated launch.</summary>
internal sealed class ApplicationRuntime
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly FileObservationRegistry _registry;
    private readonly ScanRequestProducer _scans;
    private readonly RecursiveFileWatcher _watcher;
    private readonly Task _workerCompletion;
    private int _acceptInitialMessage = 1;
    private int _disposed;

    private ApplicationRuntime(LaunchContext launch, ConverterConfiguration configuration, ILogSink log,
        Action<string> monitoringFailure, IObservationCommandQueue? commandQueue = null,
        Action<string>? startupBoundary = null, Action? workerIdle = null,
        Func<string, FileSystemWatcher>? watcherFactory = null, Action<RecursiveFileWatcher>? watcherStarted = null,
        IWatcherErrorAdapter? watcherErrorAdapter = null, Action<Action>? dispatchOnUi = null,
        IConverterConfigurationProvider? configurationProvider = null)
    {
        var clock = new SystemClock();
        var monotonic = new StopwatchMonotonicClock();
        var provider = configurationProvider ??
            new FixedConverterConfigurationProvider(configuration ?? throw new ArgumentNullException(nameof(configuration)));
        if (provider is ConverterConfigurationResolver resolver)
        {
            resolver.SetDiagnostic(log.Write);
            resolver.SetUsageLog(log.Write);
        }
        _registry = commandQueue is null
            ? new FileObservationRegistry(clock, monotonic)
            : new FileObservationRegistry(clock, monotonic, null, commandQueue);
        var scanner = new FileTreeScanner(launch.WatchedRoot, provider, _registry, diagnostic: log.Write);
        _scans = new ScanRequestProducer(scanner, launch.WatchedRoot, _cancellation.Token);
        var notifications = new FileNotificationProcessor(launch.WatchedRoot, provider, _registry, _scans, clock);
        _watcher = new RecursiveFileWatcher(launch.WatchedRoot, notifications, _scans, log.Write,
            startupBoundary is null ? null : () => startupBoundary("notifications-enabled"),
            startupBoundary is null ? null : () => startupBoundary("startup-scan-requested"), watcherFactory,
            errorAdapter: watcherErrorAdapter);
        _watcher.MonitoringFailed += monitoringFailure;

        var processor = new FileCommandProcessor(_registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
            new WindowsProcessRunner(new WindowsProcessLauncher()), provider,
            launch.LaunchDirectory, launch.ApplicationDirectory, log);
        var worker = new FileObservationWorker(_registry, monotonic, new SystemMonotonicDelay(), processor.HandleAsync,
            async token =>
            {
                return await _registry.WaitForWorkAsync(token, workerIdle).ConfigureAwait(false);
            });
        Action? onIdle = null;
        onIdle = () =>
        {
            if (Interlocked.Exchange(ref _acceptInitialMessage, 0) != 1) return;
            worker.IdleQueue -= onIdle;
            (dispatchOnUi ?? (action => action()))(() =>
            {
                if (!_registry.IsShutdown) log.Write("All files processed.");
            });
        };
        _scans.StartupScanCompleted += () =>
        {
            if (_registry.IsShutdown) return;
            worker.IdleQueue += onIdle;
            _registry.RequestQueueRecheck();
        };
        _workerCompletion = ObserveWorkerAsync(worker.RunPersistentAsync(_cancellation.Token), _registry, _cancellation.Token, monitoringFailure);

        // RecursiveFileWatcher.Start enables notifications before it submits the startup scan.
        _watcher.Start();
        watcherStarted?.Invoke(_watcher);
    }

    internal static ShutdownActions Start(LaunchContext launch, ConverterConfiguration configuration,
        ILogSink log, Action<string> monitoringFailure, IObservationCommandQueue? commandQueue = null,
        Action<string>? startupBoundary = null, Action? workerIdle = null,
        Func<string, FileSystemWatcher>? watcherFactory = null, Action<RecursiveFileWatcher>? watcherStarted = null,
        IWatcherErrorAdapter? watcherErrorAdapter = null, Action<Action>? dispatchOnUi = null,
        IConverterConfigurationProvider? configurationProvider = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(monitoringFailure);
        var runtime = new ApplicationRuntime(launch, configuration, log, monitoringFailure, commandQueue, startupBoundary, workerIdle, watcherFactory, watcherStarted, watcherErrorAdapter, dispatchOnUi, configurationProvider);
        return new ShutdownActions(
            runtime._registry.BeginShutdown,
            runtime._watcher.Dispose,
            runtime.StopScansAsync,
            runtime._cancellation.Cancel,
            () => runtime._registry.DiscardPendingCommands(),
            runtime._workerCompletion,
            runtime.Dispose);
    }

    internal static async Task ObserveWorkerAsync(Task worker, FileObservationRegistry registry,
        CancellationToken cancellationToken, Action<string> monitoringFailure)
    {
        try
        {
            await worker.ConfigureAwait(false);
            if (!registry.IsShutdown && !cancellationToken.IsCancellationRequested)
                throw new InvalidOperationException("The persistent observation worker exited before shutdown.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            monitoringFailure($"Monitoring failed: {exception.GetBaseException().Message}");
            throw;
        }
    }

    private async Task StopScansAsync() => await _scans.DisposeAsync().ConfigureAwait(false);

    private void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _cancellation.Dispose();
    }

    private sealed class StopwatchMonotonicClock : IMonotonicClock
    {
        private readonly long _origin = System.Diagnostics.Stopwatch.GetTimestamp();
        public TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(_origin);
    }
}
