using Eto.Drawing;
using Eto.Forms;
using System.Diagnostics;
using System.Reflection;
using GraphicsFileWatchdog.App;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.EtoSmoke;

[CollectionDefinition("Eto UI", DisableParallelization = true)]
public sealed class EtoUiCollection;

[Collection("Eto UI")]
public sealed class MainWindowTests
{
    [Fact]
    public async Task Changes_and_adjacent_outputs_do_not_reconvert_other_inputs()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-neighbours-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "application")).FullName;
        var tracking = Path.Combine(root, "tracking");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var settings = Path.Combine(app, "settings.json");
        await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = stub, args = $"--tracked \"{tracking}\" 120 %f %d%n.out" } }
        }));
        var inputs = Enumerable.Range(0, 4).Select(i => Path.Combine(watched, $"input{i}.x")).ToArray();
        foreach (var input in inputs) await File.WriteAllTextAsync(input, "initial");
        var log = new RecordingLogSink();
        ShutdownActions? actions = null;

        async Task WaitForConversions(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (log.ConvertedCount < count) await Task.Delay(20, timeout.Token);
        }

        try
        {
            actions = ApplicationRuntime.Start(new LaunchContext(root, app, watched),
                ConverterConfiguration.LoadFile(settings), log, message => log.Write(message));
            await WaitForConversions(4);
            await Task.Delay(TimeSpan.FromSeconds(3));
            var invocations = Path.Combine(tracking, "invocations.txt");
            Assert.Equal(4, (await File.ReadAllLinesAsync(invocations)).Length);

            await File.WriteAllTextAsync(inputs[0], "direct save");
            await WaitForConversions(5);
            await Task.Delay(TimeSpan.FromSeconds(3));
            var direct = await File.ReadAllLinesAsync(invocations);
            Assert.Equal(5, direct.Length);
            Assert.Equal(Path.GetFullPath(inputs[0]), direct[4], ignoreCase: true);
            Assert.Equal("direct save", await File.ReadAllTextAsync(Path.Combine(watched, "input0.out")));

            var temporary = Path.Combine(watched, "temporary.tmp");
            await File.WriteAllTextAsync(temporary, "replacement save");
            File.Move(temporary, inputs[0], overwrite: true);
            await WaitForConversions(6);
            await Task.Delay(TimeSpan.FromSeconds(3));
            var replaced = await File.ReadAllLinesAsync(invocations);
            Assert.Equal(6, replaced.Length);
            Assert.Equal(Path.GetFullPath(inputs[0]), replaced[5], ignoreCase: true);
            Assert.Equal("replacement save", await File.ReadAllTextAsync(Path.Combine(watched, "input0.out")));
        }
        finally
        {
            if (actions is not null)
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
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Production_runtime_integrates_file_lifecycle_move_in_and_recovery_with_real_converter()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-p053-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "application")).FullName;
        var launch = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        var tracking = Path.Combine(root, "tracking");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var settings = Path.Combine(app, "settings.json");
        await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = stub, args = $"--tracked \"{tracking}\" 120 %f %n.out" } }
        }));

        var startup = Path.Combine(watched, "startup.x");
        await File.WriteAllTextAsync(startup, "startup-v1");
        var log = new RecordingLogSink();
        var errorAdapter = new ManualWatcherErrorAdapter();
        ShutdownActions? actions = null;

        async Task WaitForConversions(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (log.ConvertedCount < count) await Task.Delay(20, timeout.Token);
        }

        async Task WaitForOutput(string path, string expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(path) || await File.ReadAllTextAsync(path, timeout.Token) != expected)
                await Task.Delay(20, timeout.Token);
        }

        try
        {
            actions = ApplicationRuntime.Start(new LaunchContext(launch, app, watched),
                ConverterConfiguration.LoadFile(settings), log,
                message => log.Write(message), watcherErrorAdapter: errorAdapter);

            await WaitForConversions(1);
            var startupOutput = Path.Combine(app, "startup.out");
            Assert.Equal("startup-v1", await File.ReadAllTextAsync(startupOutput));

            await File.WriteAllTextAsync(startup, "startup-v2");
            await WaitForConversions(2);
            Assert.Equal("startup-v2", await File.ReadAllTextAsync(startupOutput));

            var populatedSource = Directory.CreateDirectory(Path.Combine(root, "incoming", "nested")).FullName;
            await File.WriteAllTextAsync(Path.Combine(populatedSource, "moved.x"), "moved-payload");
            var movedTree = Path.Combine(watched, "imported");
            Directory.Move(Path.Combine(root, "incoming"), movedTree);
            await WaitForConversions(3);
            var movedInput = Path.Combine(movedTree, "nested", "moved.x");
            Assert.Equal("moved-payload", await File.ReadAllTextAsync(Path.Combine(app, "moved.out")));

            await File.WriteAllTextAsync(Path.Combine(movedTree, "nested", "later.x"), "later-payload");
            await WaitForConversions(4);
            Assert.Equal("later-payload", await File.ReadAllTextAsync(Path.Combine(app, "later.out")));

            var renameSource = Path.Combine(watched, "before.x");
            var oldOutput = Path.Combine(app, "before.out");
            await File.WriteAllTextAsync(renameSource, "before-payload");
            await WaitForConversions(5);
            await File.WriteAllTextAsync(oldOutput, "preserve-old-output");
            var renameTarget = Path.Combine(watched, "after.x");
            File.Move(renameSource, renameTarget);
            await WaitForConversions(6);
            Assert.Equal("preserve-old-output", await File.ReadAllTextAsync(oldOutput));
            Assert.Equal("before-payload", await File.ReadAllTextAsync(Path.Combine(app, "after.out")));
            var invocationsPath = Path.Combine(tracking, "invocations.txt");
            var renameInvocations = await File.ReadAllLinesAsync(invocationsPath);
            Assert.Equal(6, renameInvocations.Length);
            Assert.Single(renameInvocations, path => string.Equals(path, Path.GetFullPath(renameSource), StringComparison.OrdinalIgnoreCase));
            Assert.Contains(Path.GetFullPath(renameTarget), renameInvocations, StringComparer.OrdinalIgnoreCase);

            var deleteInput = Path.Combine(watched, "deleted-pending.x");
            var deleteOutput = Path.Combine(app, "deleted-pending.out");
            await File.WriteAllTextAsync(deleteOutput, "preserve-deleted-output");
            await File.WriteAllTextAsync(deleteInput, "must-not-run");
            File.Delete(deleteInput);
            await Task.Delay(TimeSpan.FromSeconds(2.4));
            Assert.Equal(6, log.ConvertedCount);
            Assert.Equal("preserve-deleted-output", await File.ReadAllTextAsync(deleteOutput));
            var invocationsAfterDelete = await File.ReadAllLinesAsync(invocationsPath);
            Assert.DoesNotContain(Path.GetFullPath(deleteInput), invocationsAfterDelete, StringComparer.OrdinalIgnoreCase);

            var recreation = Path.Combine(watched, "recreated.x");
            await File.WriteAllTextAsync(recreation, "first-incarnation");
            await WaitForConversions(7);
            var recreationOutput = Path.Combine(app, "recreated.out");
            Assert.Equal("first-incarnation", await File.ReadAllTextAsync(recreationOutput));
            File.Delete(recreation);
            await Task.Delay(100);
            await File.WriteAllTextAsync(recreation, "second-incarnation");
            await WaitForConversions(8);
            Assert.Equal("second-incarnation", await File.ReadAllTextAsync(recreationOutput));

            var gapFile = Path.Combine(watched, "gap.x");
            await File.WriteAllTextAsync(gapFile, "recovered-gap");
            errorAdapter.Raise("injected P053 recovery gap");
            await WaitForConversions(9);
            Assert.Contains(log.Messages, message => message.Contains("full recovery scan requested", StringComparison.OrdinalIgnoreCase));
            await WaitForOutput(Path.Combine(app, "gap.out"), "recovered-gap");
            Assert.Equal(1, int.Parse(await File.ReadAllTextAsync(Path.Combine(tracking, "maximum.txt"))));
            Assert.DoesNotContain(log.Messages,
                message => message.Contains("Monitoring failed", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (actions is not null)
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
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Production_runtime_processes_startup_and_late_inputs_across_real_idle_boundaries()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-p031-{Guid.NewGuid():N}");
        var launch = Directory.CreateDirectory(Path.Combine(root, "launch dir")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "application dir")).FullName;
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched", "startup", "nested")).FullName;
        var startup = Path.Combine(watched, "startup.x");
        await File.WriteAllTextAsync(startup, "startup");
        await File.WriteAllTextAsync(Path.Combine(watched, "cmd-startup.cmd"), "cmd");
        await File.WriteAllTextAsync(Path.Combine(watched, "bat-startup.bat"), "bat");
        var depth15Directory = Path.Combine(Path.Combine(root, "watched"), Path.Combine(Enumerable.Range(1, 15).Select(i => $"d{i}" ).ToArray()));
        var depth16Directory = Path.Combine(Path.Combine(root, "watched"), Path.Combine(Enumerable.Range(1, 16).Select(i => $"x{i}" ).ToArray()));
        Directory.CreateDirectory(depth15Directory);
        Directory.CreateDirectory(depth16Directory);
        await File.WriteAllTextAsync(Path.Combine(depth15Directory, "allowed.x"), "depth15");
        await File.WriteAllTextAsync(Path.Combine(depth16Directory, "excluded.x"), "depth16");
        var settings = Path.Combine(app, "settings.json");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var cmdScript = Path.Combine(app, "converter.cmd");
        var batScript = Path.Combine(app, "converter.bat");
        await File.WriteAllTextAsync(cmdScript, "@echo off\r\ncopy /y \"%~1\" \"%~2\" >nul\r\n");
        await File.WriteAllTextAsync(batScript, "@echo off\r\ncopy /y \"%~1\" \"%~2\" >nul\r\n");
        await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new
            {
                x = new { exe = stub, args = "--copy %f %n.out" },
                cmd = new { exe = cmdScript, args = "%f %n.out" },
                bat = new { exe = batScript, args = "%f %n.out" }
            }
        }));

        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedConversions = 4;
        var output = Path.Combine(app, "startup.out");
        var log = new RecordingLogSink();
        ShutdownActions? actions = null;
        try
        {
            var configuration = ConverterConfiguration.LoadFile(settings);
            actions = ApplicationRuntime.Start(new LaunchContext(launch, app, Path.Combine(root, "watched")), configuration,
                log, message => throw new InvalidOperationException(message),
                workerIdle: () =>
                {
                    if (log.ConvertedCount >= Volatile.Read(ref expectedConversions)) idle.TrySetResult();
                });

            await idle.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("startup", await File.ReadAllTextAsync(output));
            Assert.Equal("cmd", await File.ReadAllTextAsync(Path.Combine(app, "cmd-startup.out")));
            Assert.Equal("bat", await File.ReadAllTextAsync(Path.Combine(app, "bat-startup.out")));
            Assert.Equal("depth15", await File.ReadAllTextAsync(Path.Combine(app, "allowed.out")));
            Assert.False(File.Exists(Path.Combine(app, "excluded.out")));
            Assert.Contains($"Converting {startup}...", log.Messages);
            Assert.Contains("Converted", log.Messages);

            idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref expectedConversions, 5);
            var lateDirectory = Directory.CreateDirectory(Path.Combine(root, "watched", "new", "populated", "nested")).FullName;
            var late = Path.Combine(lateDirectory, "late.x");
            await File.WriteAllTextAsync(late, "late");
            await idle.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("late", await File.ReadAllTextAsync(Path.Combine(app, "late.out")));

            idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref expectedConversions, 6);
            await File.WriteAllTextAsync(late, "modified");
            await idle.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("modified", await File.ReadAllTextAsync(Path.Combine(app, "late.out")));
            Assert.Equal(6, log.Messages.Count(message => message == "Converted"));
        }
        finally
        {
            if (actions is not null)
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
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Connected_window_isolates_mixed_process_results_macro_and_launch_failures()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-p054-mixed-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var launchDir = AppContext.BaseDirectory;
        var tracking = Path.Combine(root, "tracking");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var cmd = Path.Combine(appDir, "ok.cmd");
        var bat = Path.Combine(appDir, "failed.bat");
        await File.WriteAllTextAsync(cmd, "@echo off\r\ncopy /y \"%~1\" \"%~2\" >nul\r\nexit /b 0\r\n");
        await File.WriteAllTextAsync(bat, $"@echo off\r\ncopy /y \"%~1\" \"%~2\" >nul\r\n\"{stub}\" --error-text 65001 23\r\nexit /b %errorlevel%\r\n");
        var missing = Path.Combine(appDir, "missing.exe");
        var settings = Path.Combine(appDir, "settings.json");
        await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new
            {
                x = new { exe = stub, args = "--streams 0 %f" },
                cmd = new { exe = cmd, args = "%f %n.out" },
                bat = new { exe = bat, args = "%f %n.out", utf8errors = true },
                fail = new { exe = missing, args = "%f" },
                macro = new { exe = stub, args = "%s" }
            }
        }));

        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                MainWindow? window = null;
                var context = new LaunchContext(launchDir, appDir, watched);
                var log = new TimestampedLog(new SystemClock());
                var actions = ApplicationRuntime.Start(context, ConverterConfiguration.LoadFile(settings), log,
                    message => application.AsyncInvoke(() => window?.ReportMonitoringFailure(message)));
                using (window = new MainWindow(log, context, null, action => application.AsyncInvoke(action),
                    application.Quit, shutdownActions: actions))
                {
                    window.Shown += async (_, _) =>
                    {
                        try
                        {
                            var macro = Path.Combine(watched, "macro.macro");
                            await File.WriteAllTextAsync(macro, "macro");
                            await WaitForLogContaining(log, "(arguments): Macro '%s'", 1);

                            var launchFailure = Path.Combine(watched, "launch.fail");
                            await File.WriteAllTextAsync(launchFailure, "launch");
                            await WaitForLogContaining(log, "(process launch):", 1);

                            var good = Path.Combine(watched, "good.x");
                            await File.WriteAllTextAsync(good, "good");
                            await WaitForLog(log, "Converted", 1);
                            var captured = await File.ReadAllTextAsync(Path.Combine(appDir, "captured.json"));
                            Assert.Contains("--streams", captured);
                            Assert.Contains(Path.GetFileName(good), captured);

                            var cmdInput = Path.Combine(watched, "cmd.cmd");
                            await File.WriteAllTextAsync(cmdInput, "cmd-payload");
                            await WaitForLog(log, "Converted", 2);
                            Assert.Equal("cmd-payload", await File.ReadAllTextAsync(Path.Combine(appDir, "cmd.out")));

                            var batInput = Path.Combine(watched, "bat.bat");
                            await File.WriteAllTextAsync(batInput, "bat-payload");
                            await WaitForLog(log, "Failed 23", 1);
                            await WaitForLog(log, "second 世界", 1);
                            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                                while (!window.LogArea.Text.Contains("second 世界", StringComparison.Ordinal))
                                    await Task.Delay(10, deadline.Token);
                            Assert.Equal("bat-payload", await File.ReadAllTextAsync(Path.Combine(appDir, "bat.out")));

                            var expected = new[]
                            {
                                $"Converting {macro}...", $"Preparation failed for '{macro}' (arguments): Macro '%s'",
                                $"Converting {launchFailure}...", $"Preparation failed for '{launchFailure}' (process launch):",
                                $"Converting {good}...", "Converted",
                                $"Converting {cmdInput}...", "Converted",
                                $"Converting {batInput}...", "Failed 23"
                            };
                            var visible = log.Lines.Select(line => line[(line.IndexOf(']') + 2)..]).ToArray();
                            var failedIndex = Array.IndexOf(visible, "Failed 23");
                            Assert.Equal("Ошибка: тест", visible[failedIndex + 1]);
                            Assert.Equal("second 世界", visible[failedIndex + 2]);
                            Assert.Contains("Ошибка: тест", window.LogArea.Text, StringComparison.Ordinal);
                            var relevant = visible.Where(line => line.StartsWith("Converting ", StringComparison.Ordinal) ||
                                line.StartsWith("Preparation failed", StringComparison.Ordinal) ||
                                line is "Converted" or "Failed 23").ToArray();
                            Assert.Equal(expected.Length, relevant.Length);
                            for (var index = 0; index < expected.Length; index++)
                                Assert.StartsWith(expected[index], relevant[index], StringComparison.Ordinal);
                            Assert.DoesNotContain(visible, line => line.Length > 1000 || line.StartsWith("oooo", StringComparison.Ordinal));
                            Assert.DoesNotContain(visible, line => line.Contains("Monitoring failed", StringComparison.OrdinalIgnoreCase));
                            Assert.False(File.Exists(missing));
                            window.CloseButton.PerformClick();
                        }
                        catch (Exception exception)
                        {
                            failure = new InvalidOperationException(string.Join("\n", log.Lines), exception);
                            window.CloseButton.PerformClick();
                        }
                    };
                    application.Run(window);
                    try { actions.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { }
                }
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(90)), "Mixed-process Eto scenario did not terminate.");
            Assert.Null(failure);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Connected_window_close_cancels_active_converter_without_false_result_or_late_log()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-p054-close-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var launchDir = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        var tracking = Path.Combine(root, "tracking");
        Directory.CreateDirectory(tracking);
        var settings = Path.Combine(appDir, "settings.json");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = stub, args = $"--parent \"{Path.Combine(tracking, "child.pid")}\"" } }
        }));
        await File.WriteAllTextAsync(Path.Combine(watched, "active.x"), "payload");

        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                MainWindow? window = null;
                var context = new LaunchContext(launchDir, appDir, watched);
                var log = new TimestampedLog(new SystemClock());
                var actions = ApplicationRuntime.Start(context, ConverterConfiguration.LoadFile(settings), log,
                    message => application.AsyncInvoke(() => window?.ReportMonitoringFailure(message)));
                using (window = new MainWindow(log, context, null, action => application.AsyncInvoke(action),
                    application.Quit, shutdownActions: actions))
                {
                    var ticks = 0;
                    var timer = new UITimer { Interval = 0.02 };
                    timer.Elapsed += (_, _) => ticks++;
                    window.Shown += async (_, _) =>
                    {
                        timer.Start();
                        try
                        {
                            await WaitForLog(log, $"Converting {Path.Combine(watched, "active.x")}...", 1);
                            var childPidPath = Path.Combine(tracking, "child.pid");
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                            while (!File.Exists(childPidPath)) await Task.Delay(20, timeout.Token);
                            Assert.True(ticks >= 2, "The Eto UI loop was blocked while converter was active.");
                            window.CloseButton.PerformClick();
                        }
                        catch (Exception exception) { failure = exception; window.CloseButton.PerformClick(); }
                        finally { timer.Stop(); }
                    };
                    application.Run(window);
                    try { actions.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { }
                    Assert.DoesNotContain("Converted", log.Lines.Select(line => line[(line.IndexOf(']') + 2)..]));
                }
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(30)), "Active-converter Close did not complete.");
            Assert.Null(failure);
            var childPid = int.Parse(await File.ReadAllTextAsync(Path.Combine(tracking, "child.pid")));
            Assert.False(IsProcessAlive(childPid));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connected_runtime_and_real_window_process_late_inputs_then_close_at_true_idle(bool useButton)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-p031-connected-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var launchDir = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        var tracking = Path.Combine(root, "tracking");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var settings = Path.Combine(appDir, "settings.json");
        await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = stub, args = $"--tracked \"{tracking}\" 350 %f %n.out" } }
        }));
        var input = Path.Combine(watched, "initial.x");
        await File.WriteAllTextAsync(input, "initial");
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var log = new TimestampedLog(new SystemClock());
                MainWindow? window = null;
                var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var idleCount = 0;
                var actions = ApplicationRuntime.Start(new LaunchContext(launchDir, appDir, watched),
                    ConverterConfiguration.LoadFile(settings), log,
                    message => application.AsyncInvoke(() => window?.ReportMonitoringFailure(message)),
                    workerIdle: () => { if (Interlocked.Increment(ref idleCount) >= 2) idle.TrySetResult(); });
                using (window = new MainWindow(log, new LaunchContext(launchDir, appDir, watched), null,
                    action => application.AsyncInvoke(action), application.Quit, shutdownActions: actions))
                {
                var timerTicks = 0;
                var pulse = new UITimer { Interval = 0.02 };
                pulse.Elapsed += (_, _) => timerTicks++;
                window.Shown += async (_, _) =>
                {
                    pulse.Start();
                    try
                    {
                        await WaitForLog(log, "Converted", 1);
                        await idle.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        var late = Path.Combine(watched, "late", "nested", "late.x");
                        Directory.CreateDirectory(Path.GetDirectoryName(late)!);
                        await File.WriteAllTextAsync(late, "late");
                        await WaitForLog(log, "Converted", 2);
                        await WaitForIdleCount(() => Volatile.Read(ref idleCount), 3);
                        await File.WriteAllTextAsync(late, "changed");
                        await WaitForLog(log, "Converted", 3);
                        await WaitForIdleCount(() => Volatile.Read(ref idleCount), 4);
                        Assert.True(timerTicks >= 2, "Eto event loop did not service timer callbacks while real converters ran.");
                        Assert.Equal("initial", await File.ReadAllTextAsync(Path.Combine(appDir, "initial.out")));
                        Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(appDir, "late.out")));
                        Assert.Equal(1, int.Parse(await File.ReadAllTextAsync(Path.Combine(tracking, "maximum.txt"))));
                        if (useButton)
                        {
                            window.CloseButton.PerformClick();
                            window.CloseButton.PerformClick();
                            window.Close();
                        }
                        else
                        {
                            window.Close();
                            window.CloseButton.PerformClick();
                            window.Close();
                        }
                    }
                    catch (Exception exception)
                    {
                        var captured = File.Exists(Path.Combine(appDir, "captured.json")) ? File.ReadAllText(Path.Combine(appDir, "captured.json")) : "no captured args";
                        if (File.Exists(Path.Combine(tracking, "error.txt"))) captured += "\n" + File.ReadAllText(Path.Combine(tracking, "error.txt"));
                        failure = new InvalidOperationException(string.Join("\n", log.Lines) + "\n" + captured, exception);
                        window.CloseButton.PerformClick();
                    }
                    finally { pulse.Stop(); }
                };
                application.Run(window);
                actions.WorkerCompletion.GetAwaiter().GetResult();
                }
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(30)), "Connected runtime/window fixture did not terminate.");
            Assert.Null(failure);
            Assert.Equal(0, int.Parse(await File.ReadAllTextAsync(Path.Combine(tracking, "active.txt"))));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Invalid_startup_is_shown_by_connected_window_without_starting_converter()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-p031-invalid-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var launchDir = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        var settings = Path.Combine(appDir, "settings.json");
        await File.WriteAllTextAsync(settings, "not-json");
        await File.WriteAllTextAsync(Path.Combine(watched, "input.x"), "input");
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var preparation = StartupComposition.Prepare([watched], launchDir, appDir,
                    (application, root) => ConverterConfiguration.Load(application, root));
                Assert.False(preparation.IsValid);
                var starts = 0;
                StartupComposition.TryStart(preparation, (_, _) => starts++);
                using var window = new MainWindow(new TimestampedLog(new SystemClock()), null, preparation.Diagnostic,
                    action => application.AsyncInvoke(action), application.Quit);
                window.Shown += (_, _) =>
                {
                    Assert.True(window.ErrorIndicator.Visible);
                    Assert.Contains(appDir, window.ErrorIndicator.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(0, starts);
                    window.CloseButton.PerformClick();
                };
                application.Run(window);
                Assert.Equal(0, starts);
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "Invalid-startup Eto window did not close.");
            Assert.Null(failure);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static async Task WaitForLog(TimestampedLog log, string message, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (log.Lines.Count(item => item.EndsWith(message, StringComparison.Ordinal)) >= count) return;
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForLogContaining(TimestampedLog log, string fragment, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (log.Lines.Count(item => item.Contains(fragment, StringComparison.Ordinal)) < count)
            await Task.Delay(10, timeout.Token);
    }

    private static async Task WaitForIdleCount(Func<int> count, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (count() < expected) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public void Startup_composition_rejects_invalid_root_and_configuration_before_service_start()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-startup-{Guid.NewGuid():N}");
        var app = Path.Combine(root, "application");
        var launch = Path.Combine(root, "launch");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(launch);
        var watcherStarts = 0;
        var converterStarts = 0;
        void InstrumentedStart(LaunchContext _, ConverterConfiguration __)
        {
            watcherStarts++;
            converterStarts++;
        }
        var invalidRoot = StartupComposition.Prepare([Path.Combine(root, "missing")], launch, app,
            (application, _) => ConverterConfiguration.LoadFile(Path.Combine(application, "settings.json")));
        Assert.False(StartupComposition.TryStart(invalidRoot, InstrumentedStart));
        Assert.False(invalidRoot.IsValid);
        Assert.Equal(StartupDiagnosticCode.InvalidWatchedRoot, invalidRoot.Diagnostic!.Code);
        Assert.Equal(0, watcherStarts);
        Assert.Equal(0, converterStarts);

        var watched = Path.Combine(root, "watched");
        Directory.CreateDirectory(watched);
        var settingsPath = Path.Combine(app, "settings.json");
        File.WriteAllText(settingsPath, "{\"extensions\":{\"x\":{\"exe\":12,\"args\":\"%f\"}}}");
        var invalidConfig = StartupComposition.Prepare([watched], launch, app, ConverterConfiguration.Load);
        Assert.False(StartupComposition.TryStart(invalidConfig, InstrumentedStart));
        Assert.False(invalidConfig.IsValid);
        Assert.Equal(StartupDiagnosticCode.InvalidConfiguration, invalidConfig.Diagnostic!.Code);
        Assert.Contains(Path.GetFullPath(settingsPath), invalidConfig.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("exe", invalidConfig.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, watcherStarts);
        Assert.Equal(0, converterStarts);

        var valid = StartupComposition.Prepare([watched], launch, app,
            (path, _) =>
            {
                File.WriteAllText(Path.Combine(path, "settings.json"), "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
                return ConverterConfiguration.Load(path);
            });
        Assert.True(valid.IsValid);
        Assert.True(StartupComposition.TryStart(valid, InstrumentedStart));
        Assert.Equal(launch, valid.Launch!.LaunchDirectory);
        Assert.Equal(app, valid.Launch.ApplicationDirectory);
        Assert.Equal(watched, valid.Launch.WatchedRoot);
        Assert.Equal(1, watcherStarts);
        Assert.Equal(1, converterStarts);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Startup_composition_loads_local_configuration_from_watched_root_not_launch_or_application_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-local-startup-{Guid.NewGuid():N}");
        var app = Directory.CreateDirectory(Path.Combine(root, "application")).FullName;
        var launch = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        File.WriteAllText(Path.Combine(app, "settings.json"), "{\"extensions\":{\"x\":{\"exe\":\"global\",\"args\":\"\"}}}");
        File.WriteAllText(Path.Combine(launch, ".gfwdog.json"), "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"wrong\",\"args\":\"\"}}}");
        File.WriteAllText(Path.Combine(watched, ".gfwdog.json"), "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"watched\",\"args\":\"\"}}}");

        try
        {
            var preparation = StartupComposition.Prepare([watched], launch, app,
                ConverterConfiguration.Load);

            Assert.True(preparation.IsValid, preparation.Diagnostic?.Message);
            Assert.Equal("watched", preparation.Configuration!.Converters["x"].Executable);
            Assert.Equal(watched, preparation.Launch!.WatchedRoot);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Long_root_title_keeps_its_trailing_characters()
    {
        var root = "C:\\" + new string('x', 150) + "\\important-tail";

        var title = MainWindow.MakeWindowTitle(root);

        Assert.Equal(96, title.Length);
        Assert.StartsWith("…", title, StringComparison.Ordinal);
        Assert.EndsWith("\\important-tail", title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deployment_and_window_layout_contract_is_verified_on_real_Eto_window()
    {
        Assert.True(OperatingSystem.IsWindows());
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "gfwdog.exe")));
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "settings.json")));
        var root = "C:\\" + new string('x', 150) + "\\important-tail";
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var log = new TimestampedLog(new SystemClock());
                using var window = new MainWindow(log, new LaunchContext(root, root, root), null,
                    action => application.AsyncInvoke(action), application.Quit);
                var beforeShow = $"before show: size={window.Size}; client={window.ClientSize}; " +
                    $"width={window.Width}; height={window.Height}; location={window.Location}; " +
                    $"screen={Screen.PrimaryScreen?.WorkingArea}";
                window.Shown += async (_, _) =>
                {
                    try
                    {
                        Assert.Equal(MainWindow.MakeWindowTitle(root), window.Title);
                        Assert.Equal(96, window.Title.Length);
                        Assert.StartsWith("…", window.Title, StringComparison.Ordinal);
                        Assert.EndsWith("\\important-tail", window.Title, StringComparison.Ordinal);
                        Assert.Equal(new Size(MainWindow.DefaultClientWidth, MainWindow.DefaultClientHeight),
                            window.ClientSize);
                        Assert.True(window.Resizable);
                        var screen = Screen.PrimaryScreen;
                        if (screen is not null)
                        {
                            var area = screen.WorkingArea;
                            var expected = new Point((int)(area.X + (area.Width - window.Width) / 2),
                                (int)(area.Y + (area.Height - window.Height) / 2));
                            Assert.True(Math.Abs(window.Location.X - expected.X) <= 1 &&
                                Math.Abs(window.Location.Y - expected.Y) <= 1,
                                $"{beforeShow}; screen work={area}; window screen={window.Screen?.WorkingArea}; " +
                                $"location={window.Location}; size={window.Size}; client={window.ClientSize}; " +
                                $"width={window.Width}; height={window.Height}; bounds={window.Bounds}; expected={expected}");
                        }

                        var layout = Assert.IsType<TableLayout>(window.Content);
                        Assert.Equal(new Padding(10), layout.Padding);
                        Assert.Equal(new Size(8, 8), layout.Spacing);
                        Assert.Equal(2, layout.Rows.Count);
                        Assert.True(layout.Rows[0].ScaleHeight);
                        Assert.False(layout.Rows[1].ScaleHeight);
                        Assert.Same(window.LogArea, layout.Rows[0].Cells[0].Control);
                        var bottom = Assert.IsType<TableLayout>(layout.Rows[1].Cells[0].Control);
                        Assert.Same(bottom, window.BottomRow);
                        Assert.Single(bottom.Rows);
                        Assert.Equal(3, bottom.Rows[0].Cells.Count);
                        Assert.True(bottom.Rows[0].Cells[0].ScaleWidth);
                        Assert.False(bottom.Rows[0].Cells[1].ScaleWidth);
                        Assert.Same(window.VersionLabel, bottom.Rows[0].Cells[1].Control);
                        Assert.True(bottom.Rows[0].Cells[2].ScaleWidth);
                        var errorArea = Assert.IsType<TableLayout>(window.ErrorIndicator.Parent);
                        var closeArea = Assert.IsType<TableLayout>(window.CloseButton.Parent);
                        Assert.Same(errorArea, bottom.Rows[0].Cells[0].Control);
                        Assert.Same(closeArea, bottom.Rows[0].Cells[2].Control);
                        Assert.Same(window.ClearButton, errorArea.Rows[0].Cells[0].Control);
                        Assert.Same(window.ErrorIndicator, errorArea.Rows[0].Cells[1].Control);
                        Assert.Same(window.CloseButton, closeArea.Rows[0].Cells[1].Control);
                        Assert.Equal("Очистить", window.ClearButton.Text);
                        Assert.Equal("Закрыть", window.CloseButton.Text);
                        Assert.Equal("1.0.6", window.VersionLabel.Text);
                        Assert.Equal(MainWindow.ApplicationVersion, window.VersionLabel.Text);
                        Assert.Equal(new Size(MainWindow.DefaultClientWidth, MainWindow.DefaultClientHeight),
                            window.ClientSize);
                        using var monospace = new Font(FontFamilies.Monospace, 10);
                        Assert.Equal(monospace.FamilyName, window.LogArea.Font.FamilyName);
                        Assert.Equal(10f, window.LogArea.Font.Size);
                        Assert.True(window.LogArea.ReadOnly);
                        Assert.False(window.LogArea.Wrap);

                        void AssertVersionCentered(string phase)
                        {
                            var versionCenter = bottom.Bounds.Left + window.VersionLabel.Bounds.Left +
                                window.VersionLabel.Width / 2;
                            var clientCenter = window.ClientSize.Width / 2;
                            Assert.True(Math.Abs(versionCenter - clientCenter) <= 1,
                                $"Version is not centered {phase}: clientCenter={clientCenter}; " +
                                $"versionCenter={versionCenter}; version={window.VersionLabel.Bounds}; " +
                                $"bottom={bottom.Bounds}; clear={window.ClearButton.Bounds}; " +
                                $"error={window.ErrorIndicator.Bounds}; close={window.CloseButton.Bounds}.");
                        }

                        AssertVersionCentered("initially");
                        var initialLogHeight = window.LogArea.Height;
                        var initialLogWidth = window.LogArea.Width;
                        var initialBottomHeight = bottom.Height;
                        window.ClientSize = new Size(MainWindow.DefaultClientWidth + 200,
                            MainWindow.DefaultClientHeight + 150);
                        await Task.Delay(100);
                        Assert.True(window.LogArea.Height > initialLogHeight,
                            "Resize did not expand the log area vertically.");
                        Assert.True(window.LogArea.Width > initialLogWidth,
                            "Resize did not expand the log area horizontally.");
                        Assert.Equal(initialBottomHeight, bottom.Height);
                        var clearLeft = errorArea.Bounds.Left + window.ClearButton.Bounds.Left;
                        Assert.True(clearLeft <= 2,
                            $"Clear button is not aligned to the left side: {window.ClearButton.Bounds}.");
                        var closeRight = closeArea.Bounds.Left + window.CloseButton.Bounds.Right;
                        Assert.True(closeRight <= bottom.Width,
                            $"Close button extends outside the bottom row: bottom={bottom.Bounds}; " +
                            $"closeArea={closeArea.Bounds}; button={window.CloseButton.Bounds}; " +
                            $"width={bottom.Width}.");
                        Assert.True(closeRight >= bottom.Width - 2,
                            $"Close button is not aligned to the right side of the bottom row: " +
                            $"bottom={bottom.Bounds}; closeArea={closeArea.Bounds}; " +
                            $"button={window.CloseButton.Bounds}; width={bottom.Width}.");
                        AssertVersionCentered("after resize");

                        var longDiagnostic = "monitoring failure: " + new string('x', 400);
                        window.ReportMonitoringFailure(longDiagnostic);
                        await Task.Delay(100);
                        Assert.True(window.ErrorIndicator.Visible);
                        Assert.Equal(longDiagnostic, window.ErrorIndicator.Text);
                        AssertVersionCentered("with a long diagnostic");
                        var errorRight = errorArea.Bounds.Left + window.ErrorIndicator.Bounds.Right;
                        var versionLeft = bottom.Bounds.Left + window.VersionLabel.Bounds.Left;
                        Assert.True(errorRight <= versionLeft,
                            $"The error indicator overlaps the version: errorArea={errorArea.Bounds}; " +
                            $"error={window.ErrorIndicator.Bounds}; version={window.VersionLabel.Bounds}; " +
                            $"bottom={bottom.Bounds}.");
                        Assert.Equal(initialBottomHeight, bottom.Height);

                        log.Write("layout-smoke-line-1\nlayout-smoke-line-2");
                        await Task.Delay(100);
                        Assert.Contains("[", window.LogArea.Text, StringComparison.Ordinal);
                        Assert.Contains("layout-smoke-line-1", window.LogArea.Text, StringComparison.Ordinal);
                        Assert.Contains("layout-smoke-line-2", window.LogArea.Text, StringComparison.Ordinal);
                        var markerStart = window.LogArea.Text.IndexOf("layout-smoke-line-2", StringComparison.Ordinal);
                        window.LogArea.Selection = new Range<int>(markerStart, markerStart + "layout-smoke-line-2".Length);
                        Assert.Equal("layout-smoke-line-2", window.LogArea.SelectedText);
                        window.CloseButton.PerformClick();
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                        window.CloseButton.PerformClick();
                    }
                };
                application.Run(window);
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(20)), "Deployment/layout Eto window did not close.");
        Assert.Null(failure);
    }

    [Fact]
    public void Clear_button_discards_retained_lines_and_queued_projections_keep_new_messages()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var log = new TimestampedLog(new SystemClock());
                var pending = new System.Collections.Concurrent.ConcurrentQueue<Action>();
                var holdProjections = true;
                var root = Path.GetTempPath();
                using var window = new MainWindow(log, new LaunchContext(root, root, root), null,
                    action =>
                    {
                        if (holdProjections) pending.Enqueue(action);
                        else application.AsyncInvoke(action);
                    }, application.Quit);
                window.Shown += async (_, _) =>
                {
                    try
                    {
                        window.ReportMonitoringFailure("monitoring failure");
                        await Task.Run(() => log.Write("old background message"));
                        Assert.NotEmpty(log.Lines);
                        window.ClearButton.PerformClick();
                        Assert.Empty(log.Lines);
                        Assert.True(string.IsNullOrEmpty(window.LogArea.Text));
                        window.ClearButton.PerformClick();
                        while (pending.TryDequeue(out var projection)) projection();
                        Assert.True(string.IsNullOrEmpty(window.LogArea.Text));
                        Assert.True(window.ErrorIndicator.Visible);
                        Assert.Equal("monitoring failure", window.ErrorIndicator.Text);

                        await Task.Run(() => log.Write("new background message"));
                        while (pending.TryDequeue(out var newProjection)) newProjection();
                        Assert.Single(log.Lines);
                        Assert.Contains("new background message", window.LogArea.Text, StringComparison.Ordinal);
                        Assert.DoesNotContain("old background message", window.LogArea.Text, StringComparison.Ordinal);
                    }
                    catch (Exception exception) { failure = exception; }
                    finally
                    {
                        holdProjections = false;
                        window.CloseButton.PerformClick();
                    }
                };
                application.Run(window);
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(20)), "Clear log Eto window did not close.");
        Assert.Null(failure);
    }

    [Fact]
    public void Close_button_invokes_the_injected_close_callback()
    {
        var callbackInvoked = false;
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                using var window = new MainWindow(new TimestampedLog(new SystemClock()), null,
                    new StartupDiagnostic(StartupDiagnosticCode.InvalidLaunchDirectory, "close-smoke"),
                    action => application.AsyncInvoke(action), () =>
                    {
                        callbackInvoked = true;
                        application.Quit();
                    });
                Assert.True(window.ErrorIndicator.Visible);
                Assert.Contains("close-smoke", window.ErrorIndicator.Text, StringComparison.Ordinal);
                window.Shown += (_, _) => window.CloseButton.PerformClick();
                application.Run(window);
            }
            catch (Exception exception)
            {
                failure = exception;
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

        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "Eto close callback smoke did not terminate.");
        Assert.Null(failure);
        Assert.True(callbackInvoked);
    }

    [Fact]
    public async Task Persistent_worker_fault_is_supervised_and_projected_to_gui_error_indicator()
    {
        Exception? failure = null;
        var indicated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var root = Path.GetTempPath();
                using var window = new MainWindow(new TimestampedLog(new SystemClock()),
                    new LaunchContext(root, root, root), null,
                    action => application.AsyncInvoke(action), application.Quit);
                window.Shown += (_, _) =>
                {
                    var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
                    registry.Register(Path.Combine(Path.GetTempPath(), "fault.x"), DateTimeOffset.UtcNow);
                    var worker = new FileObservationWorker(registry, new StopwatchClock(), new ImmediateDelay(),
                        (_, _) => throw new InvalidOperationException("synthetic handler fault"));
                    var workerFault = worker.RunPersistentAsync(CancellationToken.None);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ApplicationRuntime.ObserveWorkerAsync(workerFault, registry, CancellationToken.None,
                                message =>
                                {
                                    application.AsyncInvoke(() =>
                                    {
                                        window.ReportMonitoringFailure(message);
                                        indicated.TrySetResult(window.ErrorIndicator.Text);
                                        window.CloseButton.PerformClick();
                                    });
                                });
                        }
                        catch (InvalidOperationException) { }
                    });
                };
                application.Run(window);
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "Monitoring failure GUI smoke did not terminate.");
        Assert.Null(failure);
        Assert.Equal("Monitoring failed: synthetic handler fault", await indicated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Persistent_worker_wait_fault_is_supervised_and_projected_to_gui_error_indicator()
    {
        Exception? failure = null;
        var indicated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var root = Path.GetTempPath();
                using var window = new MainWindow(new TimestampedLog(new SystemClock()),
                    new LaunchContext(root, root, root), null,
                    action => application.AsyncInvoke(action), application.Quit);
                window.Shown += (_, _) =>
                {
                    var registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
                    var worker = new FileObservationWorker(registry, new StopwatchClock(), new ImmediateDelay(),
                        (_, _) => Task.CompletedTask,
                        _ => Task.FromException<bool>(new InvalidOperationException("synthetic wait fault")));
                    var workerFault = worker.RunPersistentAsync(CancellationToken.None);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ApplicationRuntime.ObserveWorkerAsync(workerFault, registry, CancellationToken.None,
                                message => application.AsyncInvoke(() =>
                                {
                                    window.ReportMonitoringFailure(message);
                                    indicated.TrySetResult(window.ErrorIndicator.Text);
                                    window.CloseButton.PerformClick();
                                }));
                        }
                        catch (InvalidOperationException) { }
                    });
                };
                application.Run(window);
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "Monitoring wait-failure GUI smoke did not terminate.");
        Assert.Null(failure);
        Assert.Equal("Monitoring failed: synthetic wait fault", await indicated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Production_composition_keeps_one_worker_alive_until_ordered_idle_shutdown()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-runtime-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configurationPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(configurationPath,
            "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configurationPath);
            var launch = new LaunchContext(root, root, root);
            var failures = new List<string>();
            var startupBoundary = new List<string>();
            var actions = ApplicationRuntime.Start(launch, configuration, new TimestampedLog(new SystemClock()), failures.Add,
                startupBoundary: startupBoundary.Add);
            Assert.Equal(new[] { "notifications-enabled", "startup-scan-requested" }, startupBoundary);
            Assert.False(actions.WorkerCompletion.IsCompleted);

            var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = new ShutdownCoordinator(actions.BeginShutdown, actions.StopWatcher,
                actions.StopScansAsync, actions.CancelWorker, actions.DiscardBacklog,
                actions.WorkerCompletion, actions.StopLogDispatch, action => action(),
                () => quit.TrySetResult(), exception => throw exception);
            await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await quit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(actions.WorkerCompletion.IsCompleted);
            Assert.Empty(failures);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Production_runtime_normal_publication_rejection_is_shown_in_real_Eto_window()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-reject-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(configPath, "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        Exception? failure = null;
        var indicated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                using var window = new MainWindow(new TimestampedLog(new SystemClock()),
                    new LaunchContext(root, root, root), null, action => application.AsyncInvoke(action), application.Quit);
                var actions = ApplicationRuntime.Start(new LaunchContext(root, root, root), ConverterConfiguration.LoadFile(configPath),
                    new TimestampedLog(new SystemClock()), message => application.AsyncInvoke(() =>
                    {
                        window.ReportMonitoringFailure(message);
                        indicated.TrySetResult(window.ErrorIndicator.Text);
                    }), new RejectingObservationQueue());
                window.Shown += async (_, _) =>
                {
                    await File.WriteAllTextAsync(Path.Combine(root, "trigger.x"), "x");
                    var message = await indicated.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Contains("queue rejected", message, StringComparison.OrdinalIgnoreCase);
                    window.CloseButton.PerformClick();
                };
                application.Run(window);
                actions.BeginShutdown();
                actions.StopWatcher();
                actions.StopScansAsync().GetAwaiter().GetResult();
                actions.CancelWorker();
                actions.DiscardBacklog();
                try { actions.WorkerCompletion.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "Publication-rejection GUI smoke did not terminate.");
            Assert.Null(failure);
            Assert.Contains("queue rejected", await indicated.Task, StringComparison.OrdinalIgnoreCase);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Production_runtime_fatal_reconnect_is_projected_to_real_Eto_window()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-fatal-reconnect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(configPath, "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        Exception? failure = null;
        var indicated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                using var window = new MainWindow(new TimestampedLog(new SystemClock()),
                    new LaunchContext(root, root, root), null, action => application.AsyncInvoke(action), application.Quit);
                var created = 0;
                var errorAdapter = new ManualWatcherErrorAdapter();
                var actions = ApplicationRuntime.Start(new LaunchContext(root, root, root), ConverterConfiguration.LoadFile(configPath),
                    new TimestampedLog(new SystemClock()), message => application.AsyncInvoke(() =>
                    {
                        window.ReportMonitoringFailure(message);
                        indicated.TrySetResult(window.ErrorIndicator.Text);
                    }), watcherFactory: path =>
                    {
                        if (Interlocked.Increment(ref created) > 1) throw new IOException("synthetic reconnect denial");
                        return new FileSystemWatcher(path);
                    }, watcherErrorAdapter: errorAdapter);
                window.Shown += async (_, _) =>
                {
                    try
                    {
                        errorAdapter.Raise("injected watcher error");
                        await indicated.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        window.CloseButton.PerformClick();
                    }
                    catch (Exception exception) { failure = exception; window.CloseButton.PerformClick(); }
                };
                application.Run(window);
                actions.BeginShutdown();
                actions.StopWatcher();
                actions.StopScansAsync().GetAwaiter().GetResult();
                actions.CancelWorker();
                actions.DiscardBacklog();
                try { actions.WorkerCompletion.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "Fatal reconnect GUI smoke did not terminate.");
            Assert.Null(failure);
            Assert.Contains("synthetic reconnect denial", await indicated.Task.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.OrdinalIgnoreCase);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Production_runtime_successful_reconnect_recovers_gap_file_without_gui_failure()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-success-reconnect-{Guid.NewGuid():N}");
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var configPath = Path.Combine(appDir, "settings.json");
        var stub = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        await File.WriteAllTextAsync(configPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = stub, args = "--copy %f %n.out" } }
        }));
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var log = new TimestampedLog(new SystemClock());
                using var window = new MainWindow(log, new LaunchContext(root, appDir, watched), null,
                    action => application.AsyncInvoke(action), application.Quit);
                var errorAdapter = new ManualWatcherErrorAdapter();
                var initialIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var idleCount = 0;
                var actions = ApplicationRuntime.Start(new LaunchContext(root, appDir, watched),
                    ConverterConfiguration.LoadFile(configPath), log,
                    message => application.AsyncInvoke(() => window.ReportMonitoringFailure(message)),
                    workerIdle: () =>
                    {
                        if (Interlocked.Increment(ref idleCount) == 1) initialIdle.TrySetResult();
                    }, watcherErrorAdapter: errorAdapter);
                window.Shown += async (_, _) =>
                {
                    try
                    {
                        await initialIdle.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        var gapFile = Path.Combine(watched, "created-during-gap.x");
                        await File.WriteAllTextAsync(gapFile, "gap-payload");
                        errorAdapter.Raise("synthetic watcher overflow");
                        Assert.True(errorAdapter.AttachmentCount >= 2, "Recovery did not attach a replacement watcher.");
                        await WaitForLog(log, "Converted", 1);
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        while (!window.LogArea.Text.Contains("Converted", StringComparison.Ordinal))
                            await Task.Delay(10, timeout.Token);
                        Assert.Equal("gap-payload", await File.ReadAllTextAsync(Path.Combine(appDir, "created-during-gap.out")));
                        Assert.False(window.ErrorIndicator.Visible);
                        Assert.DoesNotContain("Monitoring failed", window.LogArea.Text, StringComparison.OrdinalIgnoreCase);
                        window.CloseButton.PerformClick();
                    }
                    catch (Exception exception)
                    {
                        failure = new InvalidOperationException(string.Join(Environment.NewLine, log.Lines), exception);
                        window.CloseButton.PerformClick();
                    }
                };
                application.Run(window);
                actions.BeginShutdown();
                actions.StopWatcher();
                actions.StopScansAsync().GetAwaiter().GetResult();
                actions.CancelWorker();
                actions.DiscardBacklog();
                try { actions.WorkerCompletion.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            Assert.True(completed.Wait(TimeSpan.FromSeconds(25)), "Successful recovery GUI smoke did not terminate.");
            Assert.Null(failure);
            Assert.Equal("gap-payload", await File.ReadAllTextAsync(Path.Combine(appDir, "created-during-gap.out")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed class RejectingObservationQueue : IObservationCommandQueue
    {
        public bool IsEmpty => true;
        public void Enqueue(FileCommand command) => throw new InvalidOperationException("synthetic queue rejection");
        public bool TryDequeue(out FileCommand? command) { command = null; return false; }
    }

    private sealed class ManualWatcherErrorAdapter : IWatcherErrorAdapter
    {
        private readonly List<(FileSystemWatcher Watcher, ErrorEventHandler Handler)> _subscriptions = [];
        public int AttachmentCount => _subscriptions.Count;
        public void Attach(FileSystemWatcher watcher, ErrorEventHandler handler) => _subscriptions.Add((watcher, handler));
        public void Raise(string message)
        {
            var subscription = _subscriptions[^1];
            subscription.Handler(subscription.Watcher, new ErrorEventArgs(new IOException(message)));
        }
    }

    [Fact]
    public void Normal_window_close_is_intercepted_until_asynchronous_teardown_finishes()
    {
        Exception? failure = null;
        var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var application = new Application(Eto.Platforms.WinForms);
                var timeout = DateTime.UtcNow.AddSeconds(5);
                var responsivePoll = new UITimer { Interval = 0.02 };
                ShutdownActions actions = new(
                    () => { }, () => { }, () => Task.CompletedTask,
                    () => cancellationStarted.TrySetResult(), () => { },
                    workerCompletion.Task, () => { });
                using var window = new MainWindow(new TimestampedLog(new SystemClock()), null,
                    new StartupDiagnostic(StartupDiagnosticCode.InvalidLaunchDirectory, "window-close-smoke"),
                    action => application.AsyncInvoke(action), application.Quit, shutdownActions: actions);
                responsivePoll.Elapsed += (_, _) =>
                {
                    if (cancellationStarted.Task.IsCompleted)
                    {
                        if (!window.Visible) failure = new InvalidOperationException("Window closed before worker teardown completed.");
                        responsivePoll.Stop();
                        workerCompletion.TrySetResult();
                    }
                    else if (DateTime.UtcNow >= timeout)
                    {
                        failure = new TimeoutException("UI event loop did not remain responsive during shutdown.");
                        responsivePoll.Stop();
                        workerCompletion.TrySetResult();
                    }
                };
                window.Shown += (_, _) => window.Close();
                responsivePoll.Start();
                application.Run(window);
            }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        }) { IsBackground = true };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "Eto normal-close smoke did not terminate.");
        Assert.Null(failure);
    }

    [Fact]
    public async Task Shutdown_is_idempotent_and_orders_producers_before_worker_and_quit()
    {
        var calls = new List<string>();
        var teardownStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ShutdownCoordinator(
            () => calls.Add("registration"),
            () => calls.Add("watcher"),
            () => { calls.Add("scans"); return Task.CompletedTask; },
            () => calls.Add("cancel-worker"),
            () => { calls.Add("discard-backlog"); teardownStarted.TrySetResult(); },
            worker.Task,
            () => calls.Add("stop-log"),
            action => { calls.Add("dispatch-quit"); action(); },
            () => { calls.Add("quit"); quit.TrySetResult(); });

        var first = coordinator.ShutdownAsync();
        var second = coordinator.ShutdownAsync();

        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        await teardownStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "registration", "watcher", "scans", "cancel-worker", "discard-backlog" }, calls);
        worker.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await quit.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "registration", "watcher", "scans", "cancel-worker", "discard-backlog", "stop-log", "dispatch-quit", "quit" }, calls);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("worker-delay")]
    public async Task Coordinator_awaits_worker_cancellation_before_quitting(string state)
    {
        using var cancellation = new CancellationTokenSource();
        var worker = state == "idle"
            ? Task.CompletedTask
            : Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ShutdownCoordinator(() => { }, () => { }, () => Task.CompletedTask,
            cancellation.Cancel, () => { }, worker, () => { }, action => action(),
            () => quit.TrySetResult());

        await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await quit.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(state == "idle" ? worker.IsCompletedSuccessfully : worker.IsCanceled);
    }

    [Fact]
    public async Task Coordinator_cancels_and_awaits_real_worker_during_cancellable_delay_without_launch()
    {
        var clock = new StopwatchClock();
        var registry = new FileObservationRegistry(new SystemClock(), clock);
        Assert.True(registry.Register("C:\\watch\\during-delay.x", DateTimeOffset.UtcNow));
        using var cancellation = new CancellationTokenSource();
        var delay = new ObservedCancellableDelay();
        var launches = 0;
        var worker = new FileObservationWorker(registry, clock, delay, (_, _) =>
        {
            launches++;
            return Task.CompletedTask;
        });
        var completion = worker.RunAsync(cancellation.Token);
        await delay.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ShutdownCoordinator(() => { }, () => { }, () => Task.CompletedTask,
            cancellation.Cancel, () => { registry.DiscardPendingCommands(); }, completion, () => { }, action => action(),
            () => quit.TrySetResult());

        var shutdown = coordinator.ShutdownAsync();
        Assert.False(shutdown.IsCompleted);
        Assert.False(completion.IsCompleted);
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        await quit.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);

        Assert.True(delay.CancellationObserved);
        Assert.Equal(0, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Coordinator_cancels_real_worker_delay_and_reaps_foreground_converter_without_converted(bool persistent)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-shutdown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var inputPath = Path.Combine(root, "input.x");
        var childPidPath = Path.Combine(root, "child.pid");
        var configPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(inputPath, "fixture");
        await File.WriteAllTextAsync(configPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"), args = $"--parent \"{childPidPath}\"" } }
        }));

        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new StopwatchClock();
            var registry = new FileObservationRegistry(new SystemClock(), clock);
            var log = new RecordingLogSink();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, root, AppContext.BaseDirectory, log);
            using var cancellation = new CancellationTokenSource();
            var worker = new FileObservationWorker(registry, clock, new SystemMonotonicDelay(), processor.HandleAsync);
            registry.Register(inputPath, File.GetLastWriteTimeUtc(inputPath));
            var completion = persistent
                ? worker.RunPersistentAsync(cancellation.Token)
                : worker.RunAsync(cancellation.Token);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(childPidPath)) await Task.Delay(20, timeout.Token);

            var childPid = int.Parse(await File.ReadAllTextAsync(childPidPath));
            var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = new ShutdownCoordinator(registry.BeginShutdown, () => { }, () => Task.CompletedTask,
                cancellation.Cancel, () => { registry.DiscardPendingCommands(); }, completion, () => { }, action => action(),
                () => quit.TrySetResult());

            await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await quit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);

            Assert.False(IsProcessAlive(childPid));
            Assert.DoesNotContain(log.Messages, message => message == "Converted");
            Assert.Contains(log.Messages, message => message.StartsWith("Converting ", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Coordinator_closes_during_real_locked_file_retry_without_waiting_for_backlog()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-lock-shutdown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "locked.x");
        var configPath = Path.Combine(root, "settings.json");
        var cancellation = new CancellationTokenSource();
        FileObservationRegistry? registry = null;
        FileStream? heldOpen = null;
        Task? completion = null;
        await File.WriteAllTextAsync(input, "locked payload");
        await File.WriteAllTextAsync(configPath,
            "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        try
        {
            var clock = new StopwatchClock();
            registry = new FileObservationRegistry(new SystemClock(), clock);
            var retryObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var log = new CallbackLogSink(message =>
            {
                if (message.StartsWith("Waiting for exclusive access", StringComparison.Ordinal))
                    retryObserved.TrySetResult();
            });
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), ConverterConfiguration.LoadFile(configPath),
                root, root, log);
            registry.Register(input, File.GetLastWriteTimeUtc(input));
            heldOpen = new FileStream(input, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var worker = new FileObservationWorker(registry, clock, new SystemMonotonicDelay(), processor.HandleAsync);
            completion = worker.RunPersistentAsync(cancellation.Token);
            await retryObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var quitCount = 0;
            var coordinator = new ShutdownCoordinator(registry.BeginShutdown, () => { }, () => Task.CompletedTask,
                cancellation.Cancel, () => { registry.DiscardPendingCommands(); }, completion, () => { }, action => action(),
                () => Interlocked.Increment(ref quitCount));
            var firstClose = coordinator.ShutdownAsync();
            var secondClose = coordinator.ShutdownAsync();

            Assert.Same(firstClose, secondClose);
            await firstClose.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
            Assert.Equal(1, Volatile.Read(ref quitCount));
            Assert.Empty(registry.States);
            Assert.DoesNotContain(log.Messages, message => message == "Converted");
            Assert.True(registry.IsShutdown);
        }
        finally
        {
            cancellation.Cancel();
            heldOpen?.Dispose();
            if (registry is not null)
            {
                registry.BeginShutdown();
                registry.DiscardPendingCommands();
            }
            if (completion is not null)
            {
                try { await completion.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
            cancellation.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_cancels_active_discovery_or_recovery_before_releasing_worker(bool recovery)
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-scan-shutdown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "settings.json"),
            "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        BlockingEnumerationTree? tree = null;
        ScanRequestProducer? producer = null;
        FileObservationRegistry? registry = null;
        CancellationTokenSource? cancellation = null;
        Task? completion = null;
        try
        {
            registry = new FileObservationRegistry(new SystemClock(), new StopwatchClock());
            tree = new BlockingEnumerationTree(Path.Combine(root, "pending.x"));
            var scanner = new FileTreeScanner(root, ConverterConfiguration.LoadFile(Path.Combine(root, "settings.json")), registry, tree);
            producer = new ScanRequestProducer(scanner, root);
            cancellation = new CancellationTokenSource();
            var worker = new FileObservationWorker(registry, new StopwatchClock(), new SystemMonotonicDelay(), (_, _) => Task.CompletedTask);
            completion = worker.RunPersistentAsync(cancellation.Token);

            Assert.True(recovery ? producer.RequestRecoveryScan() : producer.RequestStartupScan());
            await tree.EnumerationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var quitCount = 0;
            var shutdownFailures = new List<Exception>();
            var coordinator = new ShutdownCoordinator(registry.BeginShutdown, () => { },
                async () =>
                {
                    tree.ReleaseEnumeration.TrySetResult();
                    try { await producer.DisposeAsync(); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                }, cancellation.Cancel, () => { registry.DiscardPendingCommands(); }, completion,
                () => { }, action => action(), () => Interlocked.Increment(ref quitCount), shutdownFailures.Add);

            await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref quitCount));
            Assert.Empty(shutdownFailures);
            Assert.Empty(registry.States);
            Assert.False(producer.RequestStartupScan());
            Assert.False(producer.RequestRecoveryScan());
            try { await producer.DisposeAsync(); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        finally
        {
            tree?.ReleaseEnumeration.TrySetResult();
            cancellation?.Cancel();
            if (registry is not null)
            {
                registry.BeginShutdown();
                registry.DiscardPendingCommands();
            }
            if (producer is not null)
            {
                try { await producer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
            if (completion is not null)
            {
                try { await completion.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
            cancellation?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Shutdown_discards_large_backlog_without_waiting_for_active_handler()
    {
        var clock = new StopwatchClock();
        var registry = new FileObservationRegistry(new SystemClock(), clock);
        for (var index = 0; index < 5_000; index++)
            Assert.True(registry.Register($"C:\\watch\\{index}.x", DateTimeOffset.UtcNow));

        using var cancellation = new CancellationTokenSource();
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new FileObservationWorker(registry, clock, new ImmediateDelay(), async (_, token) =>
        {
            handlerStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var completion = worker.RunPersistentAsync(cancellation.Token);
        try
        {
            await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = new ShutdownCoordinator(registry.BeginShutdown, () => { }, () => Task.CompletedTask,
                cancellation.Cancel, () => { registry.DiscardPendingCommands(); }, completion,
                () => { }, action => action(), () => quit.TrySetResult());

            await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await quit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);

            Assert.Empty(registry.States);
            Assert.False(registry.TryDequeue(out _));
        }
        finally
        {
            cancellation.Cancel();
            registry.BeginShutdown();
            registry.DiscardPendingCommands();
            try { await completion.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private sealed class StopwatchClock : IMonotonicClock
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);
    }

    private sealed class ImmediateDelay : IMonotonicDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingLogSink : ILogSink
    {
        public List<string> Messages { get; } = [];
        private int _convertedCount;
        public int ConvertedCount => Volatile.Read(ref _convertedCount);
        public void Write(string message)
        {
            lock (Messages) Messages.Add(message);
            if (message == "Converted") Interlocked.Increment(ref _convertedCount);
        }
    }

    private sealed class CallbackLogSink(Action<string> onWrite) : ILogSink
    {
        private readonly List<string> _messages = [];
        public IReadOnlyList<string> Messages { get { lock (_messages) return _messages.ToArray(); } }
        public void Write(string message)
        {
            lock (_messages) _messages.Add(message);
            onWrite(message);
        }
    }

    private sealed class BlockingEnumerationTree(string pendingFile) : IFileTree
    {
        public TaskCompletionSource EnumerationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnumeration { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerable<string> EnumerateFileSystemEntries(string directory)
        {
            EnumerationEntered.TrySetResult();
            ReleaseEnumeration.Task.GetAwaiter().GetResult();
            yield return pendingFile;
        }

        public FileAttributes GetAttributes(string path) => FileAttributes.Normal;
        public DateTime GetLastWriteTimeUtc(string path) => DateTime.UtcNow;
    }

    private sealed class ObservedCancellableDelay : IMonotonicDelay
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CancellationObserved { get; private set; }

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }
        }
    }
}
