using System.Reflection;
using System.Runtime.ExceptionServices;
using Eto.Forms;
using GraphicsFileWatchdog.App;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.EtoSmoke;

[Collection("Eto UI")]
public sealed class BackgroundLogDeliveryTests
{
    [Fact]
    public void Undelivered_projection_is_ignored_after_stop_without_disposal()
    {
        ExceptionDispatchInfo? failure = null;
        Action? queuedProjection = null;
        MainWindow? window = null;
        TimestampedLog? log = null;
        var dispatchCount = 0;
        using var completed = new ManualResetEventSlim();

        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                log = new TimestampedLog(new SystemClock());
                window = new MainWindow(log, null,
                    new StartupDiagnostic(StartupDiagnosticCode.InvalidLaunchDirectory, "queued-lifetime-ready"),
                    action =>
                    {
                        Interlocked.Increment(ref dispatchCount);
                        queuedProjection = action;
                        // Deliberately retain the scheduled invocation instead of running it on the UI loop.
                    }, application.Quit);
                Assert.NotNull(queuedProjection);
                typeof(MainWindow).GetMethod("StopLogDispatch", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, null);
                var textAfterStop = window.LogArea.Text;
                var scheduledCountAtStop = Volatile.Read(ref dispatchCount);
                queuedProjection!();
                if (!string.Equals(textAfterStop, window.LogArea.Text, StringComparison.Ordinal))
                    throw new InvalidOperationException("The undelivered projection accessed controls after dispatch was stopped.");

                log.Write("late-after-stop");
                if (Volatile.Read(ref dispatchCount) != scheduledCountAtStop)
                    throw new InvalidOperationException("Log changes dispatched after StopLogDispatch.");
                window.Dispose();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                completed.Set();
            }
        })
        {
            IsBackground = true
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "Eto event-loop thread did not terminate.");
        failure?.Throw();
        Assert.NotNull(queuedProjection);
        Assert.Equal(1, dispatchCount);
    }

    [Fact]
    public void Background_write_is_projected_on_the_real_Eto_event_loop()
    {
        string? deliveredText = null;
        ExceptionDispatchInfo? failure = null;
        ExceptionDispatchInfo? projectionFailure = null;
        var dispatchCount = 0;
        Action? queuedProjection = null;
        using var completed = new ManualResetEventSlim();
        var interactive = string.Equals(Environment.GetEnvironmentVariable("GFWDOG_ETOSMOKE_INTERACTIVE"), "1", StringComparison.Ordinal);

        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var log = new TimestampedLog(new SystemClock());
                var producerWrites = 0;
                var projectionRuns = 0;
                var lastProjectionUtc = DateTime.MinValue;
                var lastDispatchUtc = DateTime.MinValue;
                using var window = new MainWindow(log, null,
                    new StartupDiagnostic(StartupDiagnosticCode.InvalidLaunchDirectory, "smoke-ready"),
                    action =>
                    {
                        Interlocked.Increment(ref dispatchCount);
                        lastDispatchUtc = DateTime.UtcNow;
                        queuedProjection = action;
                        application.AsyncInvoke(() =>
                        {
                            try
                            {
                                action();
                                Interlocked.Increment(ref projectionRuns);
                                lastProjectionUtc = DateTime.UtcNow;
                            }
                            catch (Exception exception) { projectionFailure = ExceptionDispatchInfo.Capture(exception); }
                        });
                    }, application.Quit);
                var poll = new UITimer { Interval = 0.02 };
                var timedOut = false;
                var producerCompleted = false;
                var deadline = DateTime.UtcNow.AddSeconds(interactive ? 60 : 10);

                window.Shown += (_, _) =>
                {
                    _ = Task.Run(() =>
                    {
                        var lineCount = interactive ? 1_100 : 300;
                        for (var index = 1; index <= lineCount; index++)
                        {
                            log.Write($"overflow-smoke-line-{index:D3}");
                            Interlocked.Increment(ref producerWrites);
                            if (interactive) Thread.Sleep(1);
                        }

                        log.Write("LONG-MULTILINE-DIAGNOSTIC-PART-1\nLONG-MULTILINE-DIAGNOSTIC-PART-2-" + new string('x', 500));
                        Interlocked.Increment(ref producerWrites);
                        log.Write("VISIBLE-NEWEST-MARKER-P027");
                        Interlocked.Increment(ref producerWrites);
                        Volatile.Write(ref producerCompleted, true);
                    });
                };

                poll.Elapsed += (_, _) =>
                {
                    if (log.Lines.Count >= 302 && window.LogArea.Text.Contains("VISIBLE-NEWEST-MARKER-P027", StringComparison.Ordinal))
                    {
                        deliveredText = window.LogArea.Text;
                        if (!interactive)
                        {
                            poll.Stop();
                            application.Quit();
                        }
                    }
                    else if (DateTime.UtcNow >= deadline)
                    {
                        timedOut = true;
                        poll.Stop();
                        application.Quit();
                    }
                };

                poll.Start();
                application.Run(window);
                var projectedTextAtLifetimeEnd = window.LogArea.Text;
                queuedProjection?.Invoke();
                if (!string.Equals(projectedTextAtLifetimeEnd, window.LogArea.Text, StringComparison.Ordinal))
                    throw new InvalidOperationException("A queued log projection changed controls after the window lifetime ended.");
                var dispatchesAtClose = Volatile.Read(ref dispatchCount);
                log.Write("late-after-window-lifetime");
                if (Volatile.Read(ref dispatchCount) != dispatchesAtClose)
                    throw new InvalidOperationException("A background log was dispatched after the window lifetime ended.");
                if (timedOut)
                {
                    throw new TimeoutException($"The background log update was not projected within {(interactive ? 60 : 10)} seconds. " +
                        $"Producer completed: {Volatile.Read(ref producerCompleted)}; retained lines: {log.Lines.Count}; " +
                        $"dispatches: {Volatile.Read(ref dispatchCount)}; projected characters: {projectedTextAtLifetimeEnd.Length}; " +
                        $"writes: {Volatile.Read(ref producerWrites)}; projection runs: {Volatile.Read(ref projectionRuns)}; " +
                        $"last dispatch UTC: {lastDispatchUtc:O}; last projection UTC: {lastProjectionUtc:O}; " +
                        $"projection exception: {projectionFailure?.SourceException}.");
                }
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                completed.Set();
            }
        })
        {
            IsBackground = true
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "Eto event-loop thread did not terminate.");
        failure?.Throw();

        Assert.Contains("[", deliveredText, StringComparison.Ordinal);
        Assert.Contains("VISIBLE-NEWEST-MARKER-P027", deliveredText, StringComparison.Ordinal);
        if (interactive) Assert.DoesNotContain("overflow-smoke-line-001", deliveredText, StringComparison.Ordinal);
        Assert.Contains(interactive ? "overflow-smoke-line-104" : "overflow-smoke-line-001", deliveredText, StringComparison.Ordinal);
        Assert.Contains(interactive ? "overflow-smoke-line-1100" : "overflow-smoke-line-300", deliveredText, StringComparison.Ordinal);
    }
}
