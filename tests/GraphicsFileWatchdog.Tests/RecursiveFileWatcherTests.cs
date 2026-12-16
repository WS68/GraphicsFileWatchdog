using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class RecursiveFileWatcherTests
{
    [Fact]
    public async Task Watcher_error_is_reported_once_and_callback_failures_do_not_escape()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-watcher-error-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var scans = new ScanRequestProducer((_, _) => Task.FromResult(new FileTreeScanResult([])), root);
        var processor = new FileNotificationProcessor(root, configuration,
            new FileObservationRegistry(new SystemClock(), new StopwatchClock()), scans, new SystemClock());
        var diagnostics = new List<string>();
        var errorAdapter = new TestWatcherErrorAdapter();
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, diagnostics.Add, errorAdapter: errorAdapter);
            var notifications = new List<string>();
            watcher.MonitoringFailed += notifications.Add;
            watcher.MonitoringFailed += _ => throw new InvalidOperationException("observer boom");
            watcher.Start();
            var args = new ErrorEventArgs(new IOException("watcher boom"));
            var subscription = errorAdapter.Current!;
            var exception = Record.Exception(() => errorAdapter.Raise(subscription, args));

            Assert.Null(exception);
            Assert.False(watcher.IsMonitoringFailed);
            Assert.Single(diagnostics);
            Assert.Contains("watch re-established", diagnostics[0]);
            Assert.Empty(notifications);
            Assert.Null(Record.Exception(() => errorAdapter.Raise(subscription, args)));
            Assert.Single(diagnostics);
            Assert.Empty(notifications);
        }
        finally
        {
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("overflow")]
    [InlineData("watcher error")]
    public async Task Watcher_error_replaces_subscription_and_full_scans_for_gap_files(string error)
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var scans = new ScanRequestProducer(new FileTreeScanner(root, configuration, registry), root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        var subscriptions = new List<FileSystemWatcher>();
        var errorAdapter = new TestWatcherErrorAdapter();
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, _ => { },
                watcherFactory: path => { var item = new FileSystemWatcher(path); subscriptions.Add(item); return item; },
                errorAdapter: errorAdapter);
            watcher.Start();
            var gapFile = Path.Combine(root, "missed.puml");
            File.WriteAllText(gapFile, "gap");
            errorAdapter.RaiseCurrent(error);
            await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(gapFile)));
            Assert.Equal(2, subscriptions.Count);
            Assert.False(subscriptions[0].EnableRaisingEvents);
            Assert.True(subscriptions[1].EnableRaisingEvents);
            Assert.False(watcher.IsMonitoringFailed);
            errorAdapter.Raise(subscriptions[0], new ErrorEventArgs(new IOException("stale subscription")));
            Assert.Equal(2, subscriptions.Count);
        }
        finally
        {
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Repeated_injected_overflow_coalesces_recovery_without_parallel_scans()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-repeated-overflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var tree = new BlockingRecoveryTree(root);
        var scanner = new FileTreeScanner(root, configuration, registry, tree);
        var scans = new ScanRequestProducer(scanner, root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        var errorAdapter = new TestWatcherErrorAdapter();
        var subscriptions = new List<FileSystemWatcher>();
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, _ => { },
                watcherFactory: path => { var item = new FileSystemWatcher(path); subscriptions.Add(item); return item; },
                errorAdapter: errorAdapter);
            watcher.Start();
            await tree.Entered[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
            errorAdapter.RaiseCurrent("injected overflow one");
            errorAdapter.RaiseCurrent("injected overflow two");
            errorAdapter.RaiseCurrent("injected overflow three");
            Assert.Equal(4, subscriptions.Count);
            Assert.Equal(1, tree.MaximumActive);

            tree.Release[0].TrySetResult();
            await tree.Entered[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
            var gapFile = Path.Combine(root, "missed-during-recovery.puml");
            File.WriteAllText(gapFile, "gap");
            tree.Release[1].TrySetResult();
            await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(gapFile)));
            Assert.Equal(2, tree.Enumerations);
            Assert.Equal(1, tree.MaximumActive);
            Assert.False(watcher.IsMonitoringFailed);
        }
        finally
        {
            tree.ReleaseAll();
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Failed_reconnect_is_visible_once_and_shutdown_blocks_late_restart()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-reconnect-fail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var scanCount = 0;
        var scans = new ScanRequestProducer((_, _) => { Interlocked.Increment(ref scanCount); return Task.FromResult(new FileTreeScanResult([])); }, root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        var created = 0;
        var diagnostics = new List<string>();
        var errorAdapter = new TestWatcherErrorAdapter();
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, diagnostics.Add,
                watcherFactory: path =>
                {
                    var attempt = Interlocked.Increment(ref created);
                    return attempt == 1 ? new FileSystemWatcher(path) : throw new IOException("root denied");
                }, errorAdapter: errorAdapter);
            watcher.Start();
            errorAdapter.RaiseCurrent("injected overflow");
            Assert.Single(diagnostics);
            Assert.Contains("root denied", diagnostics[0]);
            Assert.True(watcher.IsMonitoringFailed);
            errorAdapter.RaiseCurrent("repeat");
            Assert.Equal(2, created);

            watcher.Dispose();
            errorAdapter.RaiseCurrent("late error");
            Assert.Equal(2, created);
            Assert.InRange(Volatile.Read(ref scanCount), 0, 1);
        }
        finally
        {
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Shutdown_during_active_recovery_prevents_reconnect_and_recovery_scan()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-recovery-shutdown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var disposeStarted = new ManualResetEventSlim();
        var recoveryStarted = new ManualResetEventSlim();
        var created = 0;
        var diagnostics = new List<string>();
        var errorAdapter = new TestWatcherErrorAdapter();
        var scanCount = 0;
        var scans = new ScanRequestProducer((_, _) => { Interlocked.Increment(ref scanCount); return Task.FromResult(new FileTreeScanResult([])); }, root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, diagnostics.Add,
                watcherFactory: path =>
                {
                    if (Interlocked.Increment(ref created) > 1) { entered.Set(); release.Wait(); }
                    return new FileSystemWatcher(path);
                }, recoveryStarted: recoveryStarted.Set, errorAdapter: errorAdapter,
                shutdownStarted: disposeStarted.Set);
            watcher.Start();
            var recovery = Task.Run(() => errorAdapter.RaiseCurrent("injected recovery error"));
            Assert.True(recoveryStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var dispose = Task.Run(watcher.Dispose);
            Assert.True(disposeStarted.Wait(TimeSpan.FromSeconds(5)));
            release.Set();
            await recovery.WaitAsync(TimeSpan.FromSeconds(5));
            await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            errorAdapter.RaiseCurrent("late error");
            Assert.Equal(2, created);
            Assert.False(watcher.IsMonitoringFailed);
            Assert.Empty(diagnostics);
            Assert.InRange(Volatile.Read(ref scanCount), 0, 1);
        }
        finally
        {
            release.Set();
            entered.Dispose();
            release.Dispose();
            disposeStarted.Dispose();
            recoveryStarted.Dispose();
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    private sealed class TestWatcherErrorAdapter : IWatcherErrorAdapter
    {
        private readonly Dictionary<FileSystemWatcher, ErrorEventHandler> _handlers = [];
        public FileSystemWatcher? Current => _handlers.Keys.LastOrDefault();
        public void Attach(FileSystemWatcher watcher, ErrorEventHandler handler) => _handlers[watcher] = handler;
        public void RaiseCurrent(string message) => Raise(Current!, new ErrorEventArgs(new IOException(message)));
        public void Raise(FileSystemWatcher watcher, ErrorEventArgs args) => _handlers[watcher](watcher, args);
    }

    private sealed class BlockingRecoveryTree(string root) : IFileTree
    {
        private readonly PhysicalFileTree _physical = new();
        private int _active;
        private int _maximumActive;
        private int _enumerations;
        public TaskCompletionSource[] Entered { get; } = [NewSignal(), NewSignal()];
        public TaskCompletionSource[] Release { get; } = [NewSignal(), NewSignal()];
        public int Enumerations => Volatile.Read(ref _enumerations);
        public int MaximumActive => Volatile.Read(ref _maximumActive);
        public IEnumerable<string> EnumerateFileSystemEntries(string directory)
        {
            var index = Interlocked.Increment(ref _enumerations) - 1;
            var active = Interlocked.Increment(ref _active);
            while (active > Volatile.Read(ref _maximumActive))
                Interlocked.CompareExchange(ref _maximumActive, active, Volatile.Read(ref _maximumActive));
            try
            {
                if (string.Equals(directory, root, StringComparison.OrdinalIgnoreCase) && index < Entered.Length)
                {
                    Entered[index].TrySetResult();
                    Release[index].Task.GetAwaiter().GetResult();
                }
                return _physical.EnumerateFileSystemEntries(directory);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(path);
        public DateTime GetLastWriteTimeUtc(string path) => _physical.GetLastWriteTimeUtc(path);
        public void ReleaseAll() { foreach (var release in Release) release.TrySetResult(); }
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Fact]
    public async Task Discovery_failure_is_observable_as_monitoring_failed()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-watcher-fault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var scans = new ScanRequestProducer((_, _) => Task.FromException<FileTreeScanResult>(new IOException("scan boom")), root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, _ => { });
            watcher.MonitoringFailed += message => failure.TrySetResult(message);
            watcher.Start();
            Assert.Contains("scan boom", await failure.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(watcher.IsMonitoringFailed);
        }
        finally
        {
            try { await scans.DisposeAsync(); } catch (IOException) { }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Real_recursive_watcher_discovers_startup_and_late_populated_subtree_then_disposes()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-watcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var startupFile = Path.Combine(root, "startup.puml");
        File.WriteAllText(startupFile, "startup");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var scanner = new FileTreeScanner(root, configuration, registry);
        var discoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timing = System.Diagnostics.Stopwatch.StartNew();
        var trace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Trace(string message) => trace.Enqueue($"{timing.ElapsedMilliseconds}ms thread={Environment.CurrentManagedThreadId}: {message}");
        var scans = new ScanRequestProducer(async (path, token) =>
        {
            if (path is null)
            {
                Trace($"startup scan entered canceled={token.IsCancellationRequested}");
                discoveryStarted.TrySetResult();
                await allowDiscovery.Task.WaitAsync(token);
            }
            return await scanner.ScanAsync(path, token);
        }, root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        var diagnostics = new List<string>();
        try
        {
            using (var watcher = new RecursiveFileWatcher(root, processor, scans,
                message => { diagnostics.Add(message); Trace($"watcher: {message}"); },
                notificationsEnabled: () => Trace("notifications enabled"),
                startupScanRequested: () => Trace("startup scan requested")))
            {
                Trace("starting watcher");
                watcher.Start();
                Trace($"start returned failed={watcher.IsMonitoringFailed} producer={scans.Completion.Status}");
                try { await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException exception)
                {
                    ThreadPool.GetAvailableThreads(out var workers, out var io);
                    Trace($"timeout failed={watcher.IsMonitoringFailed} producer={scans.Completion.Status} exception={scans.Completion.Exception} availableWorkers={workers} availableIO={io} threadCount={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount}");
                    throw new TimeoutException($"Startup discovery did not begin. {string.Join(" | ", trace)}", exception);
                }
                Trace("startup signal observed");

                var subtree = Path.Combine(root, "late", "nested");
                Directory.CreateDirectory(subtree);
                var populatedFile = Path.Combine(subtree, "already-here.puml");
                File.WriteAllText(populatedFile, "existing");
                await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(populatedFile)));
                allowDiscovery.TrySetResult();
                await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(startupFile)));

                var depth15 = Path.Combine(root, Path.Combine(Enumerable.Range(1, 15).Select(i => "d" + i).ToArray()));
                var depth16 = Path.Combine(root, Path.Combine(Enumerable.Range(1, 16).Select(i => "x" + i).ToArray()));
                Directory.CreateDirectory(depth15);
                Directory.CreateDirectory(depth16);
                var allowed = Path.Combine(depth15, "allowed.puml");
                var excluded = Path.Combine(depth16, "excluded.puml");
                File.WriteAllText(allowed, "allowed");
                File.WriteAllText(excluded, "excluded");
                await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(allowed)));
                await Task.Delay(300);
                Assert.DoesNotContain(Path.GetFullPath(excluded), registry.States.Keys);
                Assert.False(watcher.IsMonitoringFailed);
            }

            var afterDispose = Path.Combine(root, "after-dispose.puml");
            File.WriteAllText(afterDispose, "ignored");
            await Task.Delay(300);
            Assert.DoesNotContain(Path.GetFullPath(afterDispose), registry.States.Keys);
            Assert.Empty(diagnostics);
        }
        finally
        {
            allowDiscovery.TrySetResult();
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Real_watcher_discovers_nested_create_copy_move_and_rename_without_touching_outputs()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-watcher-matrix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(settings);
        var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
        var scans = new ScanRequestProducer(new FileTreeScanner(root, configuration, registry), root);
        var processor = new FileNotificationProcessor(root, configuration, registry, scans, new SystemClock());
        try
        {
            using var watcher = new RecursiveFileWatcher(root, processor, scans, _ => { });
            watcher.Start();
            var created = Path.Combine(root, "created", "level", "created.puml");
            Directory.CreateDirectory(Path.GetDirectoryName(created)!);
            File.WriteAllText(created, "created");
            await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(created)));

            var source = Path.Combine(root, "outside", "populated", "nested");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "copied.puml"), "copy");
            var copied = Path.Combine(root, "copied-tree");
            CopyDirectory(Path.Combine(root, "outside", "populated"), copied);
            var copiedFile = Path.Combine(copied, "nested", "copied.puml");
            await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(copiedFile)));

            var moved = Path.Combine(root, "moved-tree");
            Directory.Move(copied, moved);
            var movedFile = Path.Combine(moved, "nested", "copied.puml");
            await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(movedFile)));
            Assert.DoesNotContain(Path.GetFullPath(copiedFile), registry.States.Keys);

            var renameOld = Path.Combine(moved, "nested", "copied.puml");
            var renamed = Path.Combine(moved, "nested", "renamed.puml");
            File.Move(renameOld, renamed);
            await Eventually(() => registry.States.ContainsKey(Path.GetFullPath(renamed)));

            var output = Path.Combine(root, "moved-tree", "nested", "copied.png");
            File.WriteAllText(output, "keep-output");
            var stalePath = Path.GetFullPath(renamed);
            Assert.Contains(stalePath, registry.States.Keys);
            File.Move(renamed, Path.ChangeExtension(renamed, ".txt"));
            await Eventually(() => !registry.States.ContainsKey(stalePath));
            Assert.Equal("keep-output", File.ReadAllText(output));
            Assert.False(watcher.IsMonitoringFailed);
        }
        finally
        {
            await scans.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= until) throw new TimeoutException("Expected filesystem watcher event was not observed.");
            await Task.Delay(25);
        }
    }

    private sealed class StopwatchClock : IMonotonicClock
    {
        private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
        public TimeSpan Elapsed => _watch.Elapsed;
    }
}
