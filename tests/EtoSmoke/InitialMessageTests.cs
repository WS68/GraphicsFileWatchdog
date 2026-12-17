using System.Collections.Concurrent;
using GraphicsFileWatchdog.App;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.EtoSmoke;

public sealed class InitialMessageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initial_idle_is_reported_once_for_empty_tree_and_failed_conversions(bool withFiles)
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-initial-" + Guid.NewGuid().ToString("N"));
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var settings = Path.Combine(app, "settings.json");
        await File.WriteAllTextAsync(settings, "{\"extensions\":{\"x\":{\"exe\":\"missing-gfwdog-converter.exe\",\"args\":\"%f\"}}}");
        if (withFiles)
        {
            await File.WriteAllTextAsync(Path.Combine(watched, "one.x"), "1");
            await File.WriteAllTextAsync(Path.Combine(watched, "two.x"), "2");
        }
        var log = new RecordingLog();
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = 0;
        var actions = ApplicationRuntime.Start(new LaunchContext(root, app, watched) { InitialMessage = true },
            ConverterConfiguration.LoadFile(settings), log, log.Write,
            dispatchOnUi: action => { Interlocked.Increment(ref dispatches); action(); notified.TrySetResult(); });
        try
        {
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var messages = log.Messages.ToArray();
            Assert.Equal("All files processed.", messages[^1]);
            if (withFiles)
                Assert.Equal(2, messages.Count(message => message.Contains("process launch", StringComparison.Ordinal)));
            await File.WriteAllTextAsync(Path.Combine(watched, "late.x"), "late");
            await WaitUntilAsync(() => log.Messages.Count(message => message.Contains("process launch", StringComparison.Ordinal)) >= (withFiles ? 3 : 1));
            Assert.Single(log.Messages, message => message == "All files processed.");
            Assert.Equal(1, dispatches);
        }
        finally
        {
            await StopAsync(actions);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Disabled_flag_does_not_dispatch_and_shutdown_blocks_delayed_dispatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-initial-" + Guid.NewGuid().ToString("N"));
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var settings = Path.Combine(app, "settings.json");
        await File.WriteAllTextAsync(settings, "{\"extensions\":{\"x\":{\"exe\":\"missing.exe\",\"args\":\"%f\"}}}");
        var config = ConverterConfiguration.LoadFile(settings);
        var log = new RecordingLog();
        var dispatches = 0;
        var actions = ApplicationRuntime.Start(new LaunchContext(root, app, watched), config, log, log.Write,
            dispatchOnUi: action => { Interlocked.Increment(ref dispatches); action(); });
        try
        {
            await Task.Delay(500);
            Assert.Equal(0, dispatches);
        }
        finally { await StopAsync(actions); }

        Action? delayed = null;
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actions = ApplicationRuntime.Start(new LaunchContext(root, app, watched) { InitialMessage = true }, config, log, log.Write,
            dispatchOnUi: action => { delayed = action; scheduled.TrySetResult(); });
        try
        {
            await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await StopAsync(actions);
            delayed!();
            Assert.DoesNotContain("All files processed.", log.Messages);
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!predicate()) await Task.Delay(25, timeout.Token);
    }

    private static async Task StopAsync(ShutdownActions actions)
    {
        actions.BeginShutdown();
        actions.StopWatcher();
        await actions.StopScansAsync();
        actions.CancelWorker();
        actions.DiscardBacklog();
        try { await actions.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (OperationCanceledException) { }
        actions.StopLogDispatch();
    }

    private sealed class RecordingLog : ILogSink
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public void Write(string message) => Messages.Enqueue(message);
    }
}
