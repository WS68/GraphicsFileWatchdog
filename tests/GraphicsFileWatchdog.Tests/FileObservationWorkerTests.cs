using System.Diagnostics;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class FileObservationWorkerTests
{
    [Fact]
    public async Task Idle_event_occurs_after_active_command_and_recheck_wakes_waiting_worker()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        registry.Register("C:\\watch\\input.x", DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleCount = 0;
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        worker.IdleQueue += () => { Interlocked.Increment(ref idleCount); idle.TrySetResult(); };
        using var cancellation = new CancellationTokenSource();
        var running = worker.RunPersistentAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref idleCount));
        release.TrySetResult();
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref idleCount));
        registry.RequestQueueRecheck();
        await WaitUntilIdleAgain();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        async Task WaitUntilIdleAgain()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Volatile.Read(ref idleCount) < 2) await Task.Delay(10, timeout.Token);
        }
    }

    [Theory]
    [InlineData("preserved")]
    [InlineData("regressing")]
    [InlineData("future")]
    public async Task Filesystem_timestamp_does_not_change_monotonic_eligibility(string timestampKind)
    {
        var utc = new MutableUtcClock(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var clock = new FakeClock();
        var registry = new FileObservationRegistry(utc, clock);
        var lastWrite = timestampKind switch
        {
            "preserved" => utc.Now.AddDays(-30),
            "regressing" => utc.Now.AddDays(-365),
            _ => utc.Now.AddDays(10)
        };
        Assert.True(registry.Register("C:\\watch\\timestamp.x", lastWrite));
        var state = registry.States["C:\\watch\\timestamp.x"];
        Assert.Equal(timestampKind == "future" ? utc.Now : lastWrite, state.LastWriteUtc);

        var delay = new FakeDelay(clock);
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled.Add(command);
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Single(handled);
        Assert.Equal(TimeSpan.FromSeconds(2), handled[0].EligibleAt);
        Assert.Equal([TimeSpan.FromSeconds(2)], delay.Requested);
    }

    [Fact]
    public async Task Wall_clock_changes_during_wait_do_not_move_monotonic_eligibility()
    {
        var utc = new MutableUtcClock(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var clock = new FakeClock();
        var registry = new FileObservationRegistry(utc, clock);
        Assert.True(registry.Register("C:\\watch\\wall-clock.x", utc.Now));
        var delay = new FakeDelay(clock, () => utc.Now = utc.Now.AddYears(-3));
        FileCommand? handled = null;
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled = command;
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.NotNull(handled);
        Assert.Equal(TimeSpan.FromSeconds(2), handled!.EligibleAt);
        Assert.Equal(TimeSpan.Zero, handled.CreatedAt);
        Assert.Single(delay.Requested);
    }

    [Fact]
    public async Task Already_eligible_command_runs_without_delay()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        Assert.True(registry.Register("C:\\watch\\already-ready.x", DateTimeOffset.UtcNow));
        clock.Elapsed = TimeSpan.FromSeconds(2);
        var delay = new FakeDelay(clock);
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled.Add(command);
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Single(handled);
        Assert.Empty(delay.Requested);
    }

    [Fact]
    public async Task Rapid_observations_wait_until_latest_revision_is_eligible()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = "C:\\watch\\rapid.x";
        registry.Register(path, DateTimeOffset.UtcNow);
        var delay = new FakeDelay(clock, () =>
        {
            if (clock.Elapsed == TimeSpan.FromSeconds(2))
            {
                clock.Elapsed = TimeSpan.FromSeconds(0.3);
                registry.Register(path, DateTimeOffset.UtcNow);
                clock.Elapsed = TimeSpan.FromSeconds(0.8);
                registry.Register(path, DateTimeOffset.UtcNow);
            }
        });
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled.Add(command);
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Single(handled);
        Assert.Equal(3, handled[0].Revision);
        Assert.Equal(TimeSpan.FromSeconds(2.8), clock.Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(2.8), handled[0].EligibleAt);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], delay.Requested);
    }

    [Fact]
    public async Task Deletion_during_eligibility_wait_discards_without_handler()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        const string path = "C:\\watch\\deleted.x";
        registry.Register(path, DateTimeOffset.UtcNow);
        var delay = new FakeDelay(clock, () => registry.TryRemove(path, 1));
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled.Add(command);
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Empty(handled);
        Assert.Empty(registry.States);
    }

    [Fact]
    public async Task Rename_to_unmapped_path_discards_stale_command_before_probe_and_runner()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var root = Path.Combine(Path.GetTempPath(), "gfwdog-stale-rename-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
        var oldPath = Path.GetFullPath(Path.Combine(root, "nested", "old.x"));
        var newPath = Path.Combine(root, "nested", "old.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        File.WriteAllText(oldPath, "input");
        var configurationPath = Path.Combine(root, "settings.json");
        File.WriteAllText(configurationPath, "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        var configuration = ConverterConfiguration.LoadFile(configurationPath);
        registry.Register(oldPath, DateTimeOffset.UtcNow);
        await using var scans = new ScanRequestProducer(new FileTreeScanner(root, configuration, registry), root);
        var notifications = new FileNotificationProcessor(root, configuration, registry,
            scans, new FixedUtcClock(),
            attributes: _ => FileAttributes.Normal);
        var probe = new RecordingProbe(ExclusiveProbeResult.Available);
        var runner = new RecordingRunner();
        var processor = new FileCommandProcessor(registry, new ExistingFileSystem(oldPath), probe, runner,
            configuration, root, root, new RecordingLog());

        notifications.Process(FileNotificationKind.Renamed, newPath, oldPath);
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);
        await worker.RunAsync(CancellationToken.None);

        Assert.Empty(registry.States);
        Assert.Equal(0, probe.CallCount);
        Assert.Null(runner.Executable);
        Assert.Equal("input", File.ReadAllText(oldPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Event_during_conversion_keeps_latest_revision_and_never_runs_concurrently()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        const string firstPath = "C:\\watch\\first.x";
        const string secondPath = "C:\\watch\\second.x";
        registry.Register(firstPath, DateTimeOffset.UtcNow);
        registry.Register(secondPath, DateTimeOffset.UtcNow);
        var delay = new FakeDelay(clock);
        var active = 0;
        var maximumActive = 0;
        var observedDuringConversion = false;
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, async (command, _) =>
        {
            active++;
            maximumActive = Math.Max(maximumActive, active);
            handled.Add(command);
            if (command.Path == firstPath && !observedDuringConversion)
            {
                observedDuringConversion = true;
                registry.Register(firstPath, DateTimeOffset.UtcNow);
                await Task.Yield();
            }
            active--;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Equal(1, maximumActive);
        Assert.Equal([firstPath, secondPath, firstPath], handled.Select(command => command.Path));
        Assert.Equal(1, handled[0].Revision);
        Assert.Equal(2, handled[1].Revision);
        Assert.Equal(3, handled[2].Revision);
    }

    [Fact]
    public async Task Lock_retry_stays_behind_ready_file_and_ready_file_is_not_lost()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        const string lockedPath = "C:\\watch\\locked.x";
        const string readyPath = "C:\\watch\\ready.x";
        registry.Register(lockedPath, DateTimeOffset.UtcNow);
        registry.Register(readyPath, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var locked);
        var probe = new SequenceProbe(ExclusiveProbeResult.SharingViolation, ExclusiveProbeResult.Available);
        var runner = new RecordingRunner();
        var processor = NewProcessor(registry, new ExistingFileSystem(lockedPath), probe, runner, new RecordingLog());

        await processor.HandleAsync(locked!, CancellationToken.None);

        Assert.True(registry.TryDequeue(out var ready));
        Assert.Equal(readyPath, ready!.Path);
        var workerDelay = new FakeDelay(clock);
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, workerDelay, async (command, token) =>
        {
            handled.Add(command);
            if (command.Path == lockedPath)
                await processor.HandleAsync(command, token);
            else
                await Task.CompletedTask;
        });
        registry.Register(readyPath, DateTimeOffset.UtcNow);
        await worker.RunAsync(CancellationToken.None);

        Assert.Contains(handled, command => command.Path == readyPath);
        Assert.True(workerDelay.Requested.Count >= 1);
    }

    [Fact]
    public async Task Repeated_lock_retries_requeue_after_ready_work_and_keep_single_handler_active()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        const string lockedPath = "C:\\watch\\repeat-locked.x";
        const string readyPath = "C:\\watch\\repeat-ready.x";
        registry.Register(lockedPath, DateTimeOffset.UtcNow);
        registry.Register(readyPath, DateTimeOffset.UtcNow);
        var probe = new SequenceProbe(ExclusiveProbeResult.SharingViolation,
            ExclusiveProbeResult.SharingViolation, ExclusiveProbeResult.Available);
        var processor = NewProcessor(registry, new ExistingFileSystem(lockedPath), probe,
            new RecordingRunner(), new RecordingLog());
        var delay = new FakeDelay(clock);
        var handled = new List<string>();
        var active = 0;
        var maximumActive = 0;
        var worker = new FileObservationWorker(registry, clock, delay, async (command, token) =>
        {
            active++;
            maximumActive = Math.Max(maximumActive, active);
            handled.Add(command.Path);
            if (command.Path == lockedPath)
                await processor.HandleAsync(command, token);
            else
                registry.TryRemove(command.Path, command.Revision);
            active--;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Equal([lockedPath, readyPath, lockedPath, lockedPath], handled);
        Assert.Equal(1, maximumActive);
        Assert.Equal(3, probe.CallCount);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], delay.Requested);
        Assert.Empty(registry.States);
    }

    [Fact]
    public async Task Waits_until_monotonic_eligibility_then_handles_fresh_command_once()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        registry.Register("C:\\watch\\ready.raw", DateTimeOffset.UtcNow);
        var delay = new FakeDelay(clock);
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled.Add(command);
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(2), delay.Requested.Single());
        Assert.Single(handled);
        Assert.Equal("C:\\watch\\ready.raw", handled[0].Path);
    }

    [Fact]
    public async Task Stale_command_after_wait_is_discarded_without_calling_handler()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        registry.Register("C:\\watch\\stale.raw", DateTimeOffset.UtcNow);
        var supersedeOnce = true;
        var delay = new FakeDelay(clock, () =>
        {
            if (!supersedeOnce)
                return;
            supersedeOnce = false;
            registry.Register("C:\\watch\\stale.raw", DateTimeOffset.UtcNow);
        });
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, delay, (command, _) =>
        {
            handled.Add(command);
            return Task.CompletedTask;
        });

        await worker.RunAsync(CancellationToken.None);

        Assert.Single(handled);
        Assert.Equal(2, handled[0].Revision);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], delay.Requested);
    }

    [Fact]
    public async Task Cancellation_interrupts_delay()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        registry.Register("C:\\watch\\cancel.raw", DateTimeOffset.UtcNow);
        var delay = new BlockingDelay();
        var worker = new FileObservationWorker(registry, clock, delay, (_, _) => Task.CompletedTask);
        using var cancellation = new CancellationTokenSource();

        var run = worker.RunAsync(cancellation.Token);
        await delay.Started.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Persistent_worker_drains_then_waits_for_late_work_across_multiple_idle_cycles()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var firstHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new List<FileCommand>();
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), (command, _) =>
        {
            handled.Add(command);
            if (handled.Count == 1) firstHandled.TrySetResult();
            if (handled.Count == 2) secondHandled.TrySetResult();
            return Task.CompletedTask;
        });
        using var cancellation = new CancellationTokenSource();
        var completion = worker.RunPersistentAsync(cancellation.Token);

        Assert.False(completion.IsCompleted);
        registry.Register("C:\\late-one.raw", DateTimeOffset.UtcNow);
        await firstHandled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(completion.IsCompleted);
        registry.Register("C:\\late-two.raw", DateTimeOffset.UtcNow);
        await secondHandled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(completion.IsCompleted);
        Assert.Equal(["C:\\late-one.raw", "C:\\late-two.raw"], handled.Select(item => item.Path));

        registry.BeginShutdown();
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, handled.Count);
    }

    [Fact]
    public async Task Persistent_worker_drains_concurrent_producer_burst_in_registry_fifo_order()
    {
        const int count = 32;
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var handled = new List<FileCommand>();
        var allHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), (command, _) =>
        {
            handled.Add(command);
            if (handled.Count == count) allHandled.TrySetResult();
            return Task.CompletedTask;
        });
        using var cancellation = new CancellationTokenSource();
        var completion = worker.RunPersistentAsync(cancellation.Token);
        await Task.WhenAll(Enumerable.Range(0, count).Select(index => Task.Run(() =>
            registry.Register($"C:\\burst-{index}.raw", DateTimeOffset.UtcNow))));

        await allHandled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(count, handled.Count);
        Assert.Equal(handled.Select(item => item.Revision).Order(), handled.Select(item => item.Revision));
        Assert.False(completion.IsCompleted);
        registry.BeginShutdown();
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Persistent_worker_cancellation_terminates_an_empty_queue_wait()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        using var cancellation = new CancellationTokenSource();
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), (_, _) => Task.CompletedTask);
        var completion = worker.RunPersistentAsync(cancellation.Token);
        Assert.False(completion.IsCompleted);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        Assert.True(registry.Register("C:\\after-cancel.raw", DateTimeOffset.UtcNow));
        Assert.True(registry.TryDequeue(out var pending));
        Assert.Equal("C:\\after-cancel.raw", pending!.Path);
        registry.DiscardPendingCommands();
    }

    [Fact]
    public async Task Persistent_worker_and_finite_entry_point_share_single_consumer_gate()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maximumActive = 0;
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), async (_, _) =>
        {
            active++;
            maximumActive = Math.Max(maximumActive, active);
            entered.TrySetResult();
            await release.Task;
            active--;
        });
        using var cancellation = new CancellationTokenSource();
        registry.Register("C:\\single.raw", DateTimeOffset.UtcNow);
        var persistent = worker.RunPersistentAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var finite = worker.RunAsync(CancellationToken.None);
        Assert.False(finite.IsCompleted);

        release.TrySetResult();
        Assert.Equal(1, maximumActive);
        registry.BeginShutdown();
        await persistent.WaitAsync(TimeSpan.FromSeconds(5));
        await finite.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, maximumActive);
    }

    [Fact]
    public async Task Persistent_worker_propagates_unexpected_handler_fault()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock),
            (_, _) => Task.FromException(new InvalidOperationException("synthetic infrastructure failure")));
        registry.Register("C:\\fault.raw", DateTimeOffset.UtcNow);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.RunPersistentAsync(CancellationToken.None));
        Assert.Equal("synthetic infrastructure failure", failure.Message);
    }

    [Fact]
    public async Task Persistent_worker_propagates_wait_fault_and_waits_once_per_empty_queue()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var waitCount = 0;
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock),
            (_, _) => Task.CompletedTask,
            _ =>
            {
                Interlocked.Increment(ref waitCount);
                return Task.FromException<bool>(new InvalidOperationException("synthetic wait infrastructure failure"));
            });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.RunPersistentAsync(CancellationToken.None));

        Assert.Equal("synthetic wait infrastructure failure", failure.Message);
        Assert.Equal(1, waitCount);
    }

    [Fact]
    public async Task Persistent_worker_stays_in_one_pending_idle_wait_without_polling()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), (_, _) => Task.CompletedTask,
            _ =>
            {
                Interlocked.Increment(ref waits);
                entered.TrySetResult();
                return release.Task;
            });
        var completion = worker.RunPersistentAsync(CancellationToken.None);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(completion.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref waits));
        release.SetResult(false);
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref waits));
    }

    [Fact]
    public async Task Processor_passes_the_prepared_serialized_arguments_unchanged_to_runner()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "input file.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        var configurationPath = Path.Combine(Path.GetTempPath(), $"gfwdog-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configurationPath, "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f \\\"plain value\\\"\"}}}");
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configurationPath);
            var runner = new RecordingRunner();
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new ExistingFileSystem(path), new FixedProbe(ExclusiveProbeResult.Available),
                runner, configuration, Path.GetTempPath(), Path.GetTempPath(), log);

            await processor.HandleAsync(command!, CancellationToken.None);

            Assert.Equal("converter", runner.Executable);
            Assert.Equal($"\"{Path.GetFullPath(path)}\" \"plain value\"", runner.Arguments);
            Assert.Equal(Path.GetTempPath(), runner.WorkingDirectory);
            Assert.Equal([$"Converting {path}...", "Converted"], log.Messages);
            Assert.Empty(registry.States);
        }
        finally
        {
            File.Delete(configurationPath);
        }
    }

    [Theory]
    [InlineData("cmd")]
    [InlineData("bat")]
    public async Task Processor_runs_explicit_cmd_and_bat_through_shared_worker_path(string scriptExtension)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-script {Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched files")).FullName;
        var scriptPath = Path.Combine(appDirectory, $"simple script.{scriptExtension}");
        var inputPath = Path.Combine(watchDirectory, "input diagram.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var outputPath = Path.Combine(appDirectory, "captured.txt");
        var script = "@echo off\r\n>captured.txt echo %~1\r\n>>captured.txt echo %~2\r\nexit /b 23\r\n";
        await File.WriteAllTextAsync(scriptPath, script, System.Text.Encoding.Default);

        var configPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(configPath,
            System.Text.Json.JsonSerializer.Serialize(new { extensions = new { puml = new { exe = scriptPath, args = "%f %n.svg" } } }));

        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var monotonicClock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), monotonicClock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, monotonicClock, new FakeDelay(monotonicClock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            Assert.Equal([Path.GetFullPath(inputPath), "input diagram.svg"], await File.ReadAllLinesAsync(outputPath));
            Assert.Equal([$"Converting {Path.GetFullPath(inputPath)}...", "Failed 23"], log.Messages);
            Assert.Empty(registry.States);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("cmd", 0)]
    [InlineData("bat", 23)]
    public async Task Processor_script_fixture_observes_composite_file_token_and_application_directory(string extension, int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-script-int {Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched files")).FullName;
        var scriptPath = Path.Combine(appDirectory, $"fixture script.{extension}");
        var inputPath = Path.Combine(watchDirectory, "diagram 世界.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var capturedPath = Path.Combine(appDirectory, "captured.json");
        var configPath = Path.Combine(root, "settings.json");
        var script = $"@echo off\r\n\"{Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe")}\" \"%~1\" --record-invocation {exitCode}\r\nexit /b %errorlevel%\r\n";
        await File.WriteAllTextAsync(scriptPath, script, System.Text.Encoding.Default);
        await File.WriteAllTextAsync(configPath,
            System.Text.Json.JsonSerializer.Serialize(new { extensions = new { puml = new { exe = scriptPath, args = "%d%n.svg" } } }));
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(capturedPath));
            Assert.NotNull(captured);
            Assert.Equal(appDirectory, captured!["WorkingDirectory"].GetString());
            Assert.Equal([Path.Combine(watchDirectory, "diagram 世界.svg"), "--record-invocation", exitCode.ToString()],
                captured["Arguments"].EnumerateArray().Select(value => value.GetString()!).ToArray());
            AssertStreamFixtureLog(log.Messages, inputPath, exitCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("cmd", 0)]
    [InlineData("cmd", 23)]
    [InlineData("bat", 0)]
    [InlineData("bat", 23)]
    public async Task Processor_script_fixture_observes_two_file_tokens_and_application_directory(string extension, int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-script-two-token {Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched files")).FullName;
        var scriptPath = Path.Combine(appDirectory, $"fixture script.{extension}");
        var inputPath = Path.Combine(watchDirectory, "diagram 世界.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var capturedPath = Path.Combine(appDirectory, "captured.json");
        var configPath = Path.Combine(root, "settings.json");
        var stubPath = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var script = $"@echo off\r\n\"{stubPath}\" \"%~1\" \"%~2\" --record-invocation {exitCode}\r\nexit /b %errorlevel%\r\n";
        await File.WriteAllTextAsync(scriptPath, script, System.Text.Encoding.Default);
        await File.WriteAllTextAsync(configPath,
            System.Text.Json.JsonSerializer.Serialize(new { extensions = new { puml = new { exe = scriptPath, args = "%f %n.svg" } } }));
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(capturedPath));
            Assert.NotNull(captured);
            Assert.Equal(appDirectory, captured!["WorkingDirectory"].GetString());
            Assert.Equal([Path.GetFullPath(inputPath), "diagram 世界.svg", "--record-invocation", exitCode.ToString()],
                captured["Arguments"].EnumerateArray().Select(value => value.GetString()!).ToArray());
            AssertStreamFixtureLog(log.Messages, inputPath, exitCode);
            Assert.Empty(registry.States);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("cmd", 0)]
    [InlineData("cmd", 23)]
    [InlineData("bat", 0)]
    [InlineData("bat", 23)]
    public async Task Processor_script_fixture_handles_ordinary_names_and_returns_script_exit_code(string extension, int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-ordinary-{Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var scriptPath = Path.Combine(appDirectory, $"fixture.{extension}");
        var inputPath = Path.Combine(watchDirectory, "diagram.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var configPath = Path.Combine(root, "settings.json");
        var stubPath = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var script = $"@echo off\r\n\"{stubPath}\" \"%~1\" \"%~2\" --record-invocation {exitCode}\r\nexit /b %errorlevel%\r\n";
        await File.WriteAllTextAsync(scriptPath, script, System.Text.Encoding.Default);
        await File.WriteAllTextAsync(configPath,
            System.Text.Json.JsonSerializer.Serialize(new { extensions = new { puml = new { exe = scriptPath, args = "%f %n.svg" } } }));
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(Path.Combine(appDirectory, "captured.json")));
            Assert.NotNull(captured);
            Assert.Equal(appDirectory, captured!["WorkingDirectory"].GetString());
            Assert.Equal([Path.GetFullPath(inputPath), "diagram.svg", "--record-invocation", exitCode.ToString()],
                captured["Arguments"].EnumerateArray().Select(value => value.GetString()!).ToArray());
            AssertStreamFixtureLog(log.Messages, inputPath, exitCode);
            Assert.Empty(registry.States);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("cmd", 0)]
    [InlineData("cmd", 23)]
    [InlineData("bat", 0)]
    [InlineData("bat", 23)]
    public async Task Processor_script_fixture_drains_both_streams_and_observes_exit_code(string extension, int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-script-streams {Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched files")).FullName;
        var scriptPath = Path.Combine(appDirectory, $"fixture script.{extension}");
        var inputPath = Path.Combine(watchDirectory, "diagram 世界.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var capturedPath = Path.Combine(appDirectory, "captured.json");
        var configPath = Path.Combine(root, "settings.json");
        var stubPath = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var script = $"@echo off\r\n\"{stubPath}\" \"--record-invocation\" {exitCode}\r\nexit /b %errorlevel%\r\n";
        await File.WriteAllTextAsync(scriptPath, script, System.Text.Encoding.Default);
        await File.WriteAllTextAsync(configPath,
            System.Text.Json.JsonSerializer.Serialize(new { extensions = new { puml = new { exe = scriptPath, args = string.Empty } } }));
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(capturedPath));
            Assert.NotNull(captured);
            Assert.Equal(appDirectory, captured!["WorkingDirectory"].GetString());
            Assert.Equal(["--record-invocation", exitCode.ToString()],
                captured["Arguments"].EnumerateArray().Select(value => value.GetString()!).ToArray());
            AssertStreamFixtureLog(log.Messages, inputPath, exitCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task Processor_exe_fixture_observes_two_expanded_file_tokens_and_application_directory(int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-exe-int {Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched files")).FullName;
        var inputPath = Path.Combine(watchDirectory, "diagram 世界.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var capturedPath = Path.Combine(appDirectory, "captured.json");
        var configPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(configPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { puml = new { exe = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"), args = $"%f %n.svg --record-invocation {exitCode}" } }
        }));
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(capturedPath));
            Assert.NotNull(captured);
            Assert.Equal(appDirectory, captured!["WorkingDirectory"].GetString());
            Assert.Equal([Path.GetFullPath(inputPath), "diagram 世界.svg", "--record-invocation", exitCode.ToString()],
                captured["Arguments"].EnumerateArray().Select(value => value.GetString()!).ToArray());
            AssertStreamFixtureLog(log.Messages, inputPath, exitCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task Processor_exe_fixture_observes_composite_file_token_and_application_directory(int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-exe-composite {Guid.NewGuid():N}");
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched files")).FullName;
        var inputPath = Path.Combine(watchDirectory, "diagram 世界.puml");
        await File.WriteAllTextAsync(inputPath, "fixture");
        var capturedPath = Path.Combine(appDirectory, "captured.json");
        var configPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(configPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { puml = new { exe = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"), args = $"%d%n.svg --record-invocation {exitCode}" } }
        }));
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            var log = new RecordingLog();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, watchDirectory, appDirectory, log);
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);

            await worker.RunAsync(CancellationToken.None);

            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(capturedPath));
            Assert.NotNull(captured);
            Assert.Equal(appDirectory, captured!["WorkingDirectory"].GetString());
            Assert.Equal([Path.Combine(watchDirectory, "diagram 世界.svg"), "--record-invocation", exitCode.ToString()],
                captured["Arguments"].EnumerateArray().Select(value => value.GetString()!).ToArray());
            AssertStreamFixtureLog(log.Messages, inputPath, exitCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Real_missing_executable_failure_isolated_then_same_program_path_runs_next_input_after_appearing()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-missing-program-{Guid.NewGuid():N}");
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(root, "application")).FullName;
        var watchDirectory = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var firstPath = Path.Combine(watchDirectory, "first.x");
        var secondPath = Path.Combine(watchDirectory, "second.x");
        var executable = Path.Combine(applicationDirectory, "converter.exe");
        var capturePath = Path.Combine(applicationDirectory, "captured.json");
        var configurationPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(firstPath, "first");
        await File.WriteAllTextAsync(secondPath, "second");
        await File.WriteAllTextAsync(configurationPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = executable, args = "--record-invocation 0" } }
        }));

        try
        {
            var configuration = ConverterConfiguration.LoadFile(configurationPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            var log = new RecordingLog();
            var runner = new WindowsProcessRunner(new WindowsProcessLauncher());
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                runner, configuration, watchDirectory, applicationDirectory, log);

            registry.Register(firstPath, DateTimeOffset.UtcNow);
            Assert.True(registry.TryDequeue(out var first));
            await processor.HandleAsync(first!, CancellationToken.None);
            Assert.Contains(log.Messages, message => message.Contains("process launch", StringComparison.Ordinal)
                && message.Contains(executable, StringComparison.Ordinal));
            Assert.DoesNotContain("Converted", log.Messages);

            foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, "ProcessStub" + suffix),
                    Path.Combine(applicationDirectory, "ProcessStub" + suffix));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"), executable);

            Assert.True(registry.Register(secondPath, DateTimeOffset.UtcNow));
            var worker = new FileObservationWorker(registry, clock, new FakeDelay(clock), processor.HandleAsync);
            await worker.RunAsync(CancellationToken.None);

            Assert.Empty(registry.States);
            Assert.Contains("Converted", log.Messages);
            Assert.Equal($"Converting {Path.GetFullPath(secondPath)}...", log.Messages[^2]);
            Assert.Equal("Converted", log.Messages[^1]);
            var captured = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                await File.ReadAllTextAsync(capturePath));
            Assert.NotNull(captured);
            Assert.Equal(["--record-invocation", "0"], captured!["Arguments"].EnumerateArray()
                .Select(value => value.GetString()!).ToArray());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Real_hung_foreground_process_is_reaped_on_cancellation_without_converted_log()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-hung-process-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var inputPath = Path.Combine(root, "hung.x");
        var pidPath = Path.Combine(root, "process.pid");
        var configurationPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(inputPath, "fixture");
        await File.WriteAllTextAsync(configurationPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            extensions = new { x = new { exe = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"), args = $"--hang \"{pidPath}\"" } }
        }));
        int? processId = null;

        try
        {
            var configuration = ConverterConfiguration.LoadFile(configurationPath);
            var clock = new FakeClock();
            var registry = new FileObservationRegistry(new FixedUtcClock(), clock);
            var log = new RecordingLog();
            registry.Register(inputPath, DateTimeOffset.UtcNow);
            Assert.True(registry.TryDequeue(out var command));
            using var cancellation = new CancellationTokenSource();
            var processor = new FileCommandProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(),
                new WindowsProcessRunner(new WindowsProcessLauncher()), configuration, root, root, log);
            var conversion = processor.HandleAsync(command!, cancellation.Token);

            using (var markerDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                while (!File.Exists(pidPath))
                    await Task.Delay(20, markerDeadline.Token);
            }
            processId = int.Parse(await File.ReadAllTextAsync(pidPath));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conversion);
            Assert.False(IsProcessAlive(processId.Value));
            Assert.Equal([$"Converting {Path.GetFullPath(inputPath)}..."], log.Messages);
            Assert.DoesNotContain(log.Messages, message => message == "Converted" || message.StartsWith("Failed ", StringComparison.Ordinal));
        }
        finally
        {
            if (processId is int pid && IsProcessAlive(pid))
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Processor_logs_start_and_failure_then_continues_to_next_input()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var firstPath = Path.Combine(Path.GetTempPath(), "first.x");
        var secondPath = Path.Combine(Path.GetTempPath(), "second.x");
        registry.Register(firstPath, DateTimeOffset.UtcNow);
        registry.Register(secondPath, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var first);
        registry.TryDequeue(out var second);
        var runner = new FailOnceRunner();
        var log = new RecordingLog();
        var processor = NewProcessor(registry, new ExistingFileSystem(firstPath),
            new FixedProbe(ExclusiveProbeResult.Available), runner, log);

        await processor.HandleAsync(first!, CancellationToken.None);
        // Make the next queued input eligible to exercise per-file failure isolation.
        var secondProcessor = NewProcessor(registry, new ExistingFileSystem(secondPath),
            new FixedProbe(ExclusiveProbeResult.Available), runner, log);
        await secondProcessor.HandleAsync(second!, CancellationToken.None);

        Assert.Equal([$"Converting {firstPath}...", "Preparation failed for " + $"'{firstPath}' (process launch): synthetic launch failure",
            $"Converting {secondPath}...", "Converted"], log.Messages);
    }

    [Theory]
    [InlineData(0, "Converted")]
    [InlineData(9, "Failed 9")]
    public async Task Processor_publishes_exactly_one_exit_result_line(int exitCode, string expectedResult)
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "exit-code.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        var log = new RecordingLog();
        var processor = NewProcessor(registry, new ExistingFileSystem(path),
            new FixedProbe(ExclusiveProbeResult.Available), new ExitCodeRunner(exitCode), log);

        await processor.HandleAsync(command!, CancellationToken.None);

        Assert.Equal([$"Converting {path}...", expectedResult], log.Messages);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public async Task Processor_only_publishes_error_output_after_failure(int exitCode)
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "stderr.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        var log = new RecordingLog();
        var processor = NewProcessor(registry, new ExistingFileSystem(path), new FixedProbe(ExclusiveProbeResult.Available),
            new ErrorOutputRunner(exitCode), log);
        await processor.HandleAsync(command!, CancellationToken.None);
        if (exitCode == 0) Assert.Equal([$"Converting {path}...", "Converted"], log.Messages);
        else Assert.Equal([$"Converting {path}...", "Failed 9", "Ошибка\nsecond", "Converter standard error was truncated."], log.Messages);
    }

    [Fact]
    public async Task Processor_logs_termination_failure_without_converted_result()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "termination-failure.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        var log = new RecordingLog();
        var runner = new ExceptionRunner(new ProcessTerminationException(new InvalidOperationException("simulated stop failure")));
        var processor = NewProcessor(registry, new ExistingFileSystem(path),
            new FixedProbe(ExclusiveProbeResult.Available), runner, log);

        await processor.HandleAsync(command!, CancellationToken.None);

        Assert.Equal(1, runner.CallCount);
        Assert.Equal(2, log.Messages.Count);
        Assert.Equal($"Converting {path}...", log.Messages[0]);
        Assert.Contains("Process termination failed", log.Messages[1], StringComparison.Ordinal);
        Assert.Contains("simulated stop failure", log.Messages[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Converted", log.Messages);
    }

    [Fact]
    public async Task Processor_propagates_runner_cancellation_without_converted_result()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "canceled-conversion.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        using var cancellation = new CancellationTokenSource();
        var log = new RecordingLog();
        var runner = new CancelingRunner(cancellation);
        var processor = NewProcessor(registry, new ExistingFileSystem(path),
            new FixedProbe(ExclusiveProbeResult.Available), runner, log);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.HandleAsync(command!, cancellation.Token));

        Assert.Equal(1, runner.CallCount);
        Assert.Equal([$"Converting {path}..."], log.Messages);
        Assert.DoesNotContain("Converted", log.Messages);
    }

    [Fact]
    public async Task Processor_missing_input_removes_only_matching_state_without_retry_or_runner()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "missing.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        var runner = new RecordingRunner();
        var probe = new RecordingProbe(ExclusiveProbeResult.Missing);
        var processor = NewProcessor(registry, new ExistingFileSystem(null), probe, runner, new RecordingLog());

        await processor.HandleAsync(command!, CancellationToken.None);

        Assert.Empty(registry.States);
        Assert.False(registry.TryDequeue(out _));
        Assert.Equal(0, probe.CallCount);
        Assert.Null(runner.Executable);
    }

    [Fact]
    public async Task Real_file_disappearing_between_precheck_and_open_removes_only_matching_revision()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-probe-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "input.x");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var clock = new FakeClock();
            var registry = NewRegistry(clock);
            registry.Register(path, DateTimeOffset.UtcNow);
            registry.TryDequeue(out var command);
            var runner = new RecordingRunner();
            FileObservationRegistry? observedRegistry = null;
            var probe = new ExclusiveFileProbe(candidate =>
            {
                Assert.True(File.Exists(candidate)); // Processor's precheck already passed.
                File.Delete(candidate);
                observedRegistry!.Register(candidate, DateTimeOffset.UtcNow);
            });
            observedRegistry = registry;
            var processor = NewProcessor(registry, new PhysicalFileSystem(), probe, runner, new RecordingLog());

            await processor.HandleAsync(command!, CancellationToken.None);

            Assert.False(File.Exists(path));
            Assert.Equal(command!.Revision + 1, registry.States[path].Revision);
            Assert.True(registry.TryDequeue(out var newer));
            Assert.Equal(command.Revision + 1, newer!.Revision);
            Assert.False(registry.TryDequeue(out _));
            Assert.Null(runner.Executable);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Real_missing_file_during_sharing_retry_does_not_retry_or_launch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-probe-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "input.x");
        File.WriteAllBytes(path, [4, 5]);
        try
        {
            var clock = new FakeClock();
            var registry = NewRegistry(clock);
            registry.Register(path, DateTimeOffset.UtcNow);
            registry.TryDequeue(out var command);
            var runner = new RecordingRunner();
            var processor = NewProcessor(registry, new PhysicalFileSystem(), new ExclusiveFileProbe(), runner, new RecordingLog());
            using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await processor.HandleAsync(command!, CancellationToken.None);

            Assert.True(registry.TryDequeue(out var retry));
            Assert.Equal(command!.Revision, retry!.Revision);
            File.Delete(path);
            await processor.HandleAsync(retry, CancellationToken.None);

            Assert.False(File.Exists(path));
            Assert.Empty(registry.States);
            Assert.False(registry.TryDequeue(out _));
            Assert.Null(runner.Executable);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Sharing_violation_appends_retry_behind_existing_fifo_tail_and_logs_once_until_recovery()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var firstPath = Path.Combine(Path.GetTempPath(), "locked.x");
        var secondPath = Path.Combine(Path.GetTempPath(), "ready.x");
        registry.Register(firstPath, DateTimeOffset.UtcNow);
        registry.Register(secondPath, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var first);
        clock.Elapsed = TimeSpan.FromSeconds(7);
        var log = new RecordingLog();
        var probe = new SequenceProbe(ExclusiveProbeResult.SharingViolation, ExclusiveProbeResult.SharingViolation, ExclusiveProbeResult.Available);
        var processor = NewProcessor(registry, new ExistingFileSystem(firstPath), probe, new RecordingRunner(), log);

        await processor.HandleAsync(first!, CancellationToken.None);
        await processor.HandleAsync(first!, CancellationToken.None);

        Assert.True(registry.TryDequeue(out var tail));
        Assert.Equal(secondPath, tail!.Path);
        Assert.True(registry.TryDequeue(out var retry));
        Assert.Equal(firstPath, retry!.Path);
        Assert.Equal(first!.Revision, retry.Revision);
        Assert.Equal(TimeSpan.FromSeconds(7), retry.CreatedAt);
        Assert.Equal(TimeSpan.FromSeconds(9), retry.EligibleAt);
        Assert.Single(log.Messages);

        await processor.HandleAsync(retry, CancellationToken.None);
        Assert.Contains(log.Messages, message => message.StartsWith("Exclusive access recovered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stale_command_does_not_retry_and_nonsharing_error_is_terminal()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "probe.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var stale);
        registry.Register(path, DateTimeOffset.UtcNow);
        var staleProcessor = NewProcessor(registry, new ExistingFileSystem(path), new FixedProbe(ExclusiveProbeResult.SharingViolation), new RecordingRunner(), new RecordingLog());
        await staleProcessor.HandleAsync(stale!, CancellationToken.None);
        Assert.True(registry.TryDequeue(out var current));
        Assert.Equal(2, current!.Revision);
        Assert.False(registry.TryDequeue(out _));

        var log = new RecordingLog();
        var runner = new RecordingRunner();
        var processor = NewProcessor(registry, new ExistingFileSystem(path), new FixedProbe(ExclusiveProbeResult.AccessDenied), runner, log);
        await processor.HandleAsync(current, CancellationToken.None);
        Assert.Empty(registry.States);
        Assert.False(registry.TryDequeue(out _));
        Assert.Null(runner.Executable);
        Assert.Contains(log.Messages, message => message.Contains("AccessDenied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Access_denied_removes_only_matching_state_without_lock_retry_polling()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var deniedPath = Path.Combine(Path.GetTempPath(), "denied.x");
        var unrelatedPath = Path.Combine(Path.GetTempPath(), "unrelated.x");
        registry.Register(deniedPath, DateTimeOffset.UtcNow);
        registry.Register(unrelatedPath, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var denied);
        var runner = new RecordingRunner();
        var log = new RecordingLog();
        var processor = NewProcessor(registry, new ExistingFileSystem(deniedPath),
            new FixedProbe(ExclusiveProbeResult.AccessDenied), runner, log);

        await processor.HandleAsync(denied!, CancellationToken.None);

        Assert.False(registry.States.ContainsKey(deniedPath));
        Assert.True(registry.States.ContainsKey(unrelatedPath));
        Assert.True(registry.TryDequeue(out var unrelated));
        Assert.Equal(unrelatedPath, unrelated!.Path);
        Assert.False(registry.TryDequeue(out _));
        Assert.Null(runner.Executable);
        Assert.Contains(log.Messages, message => message.Contains("AccessDenied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Event_after_claim_survives_old_completion_and_cancel_or_stale_before_claim_skips_runner()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "race.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var oldCommand);
        var runner = new RecordingRunner(() => registry.Register(path, DateTimeOffset.UtcNow));
        var processor = NewProcessor(registry, new ExistingFileSystem(path), new FixedProbe(ExclusiveProbeResult.Available), runner, new RecordingLog());
        await processor.HandleAsync(oldCommand!, CancellationToken.None);
        Assert.Equal(2, registry.States[path].Revision);

        registry.TryDequeue(out var newCommand);
        using var cancellation = new CancellationTokenSource();
        var cancelingProbe = new FixedProbe(ExclusiveProbeResult.Available, cancellation.Cancel);
        var canceled = NewProcessor(registry, new ExistingFileSystem(path), cancelingProbe, new RecordingRunner(), new RecordingLog());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.HandleAsync(newCommand!, cancellation.Token));
        Assert.Equal(2, registry.States[path].Revision);
    }

    [Fact]
    public async Task Event_during_probe_makes_command_stale_before_claim()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "preclaim.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var command);
        var probe = new FixedProbe(ExclusiveProbeResult.Available, () => registry.Register(path, DateTimeOffset.UtcNow));
        var runner = new RecordingRunner();
        var processor = NewProcessor(registry, new ExistingFileSystem(path), probe, runner, new RecordingLog());

        await processor.HandleAsync(command!, CancellationToken.None);

        Assert.Null(runner.Executable);
        Assert.Equal(2, registry.States[path].Revision);
    }

    [Fact]
    public async Task Event_during_probe_prevents_old_command_from_publishing_retry_after_recreation()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "retry-recreated.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var oldCommand);
        var probe = new FixedProbe(ExclusiveProbeResult.SharingViolation, () =>
        {
            registry.RemovePathOrSubtree(path);
            registry.Register(path, DateTimeOffset.UtcNow);
        });
        var processor = NewProcessor(registry, new ExistingFileSystem(path), probe, new RecordingRunner(), new RecordingLog());

        await processor.HandleAsync(oldCommand!, CancellationToken.None);

        Assert.True(registry.TryDequeue(out var recreated));
        Assert.Equal(oldCommand!.Revision + 1, recreated!.Revision);
        Assert.False(registry.TryDequeue(out _));
        Assert.True(registry.IsFresh(recreated));
    }

    [Fact]
    public async Task Event_after_claim_is_preserved_when_old_runner_completes_later()
    {
        var clock = new FakeClock();
        var registry = NewRegistry(clock);
        var path = Path.Combine(Path.GetTempPath(), "completion-interleave.x");
        registry.Register(path, DateTimeOffset.UtcNow);
        registry.TryDequeue(out var oldCommand);
        var runner = new HeldCompletionRunner();
        var processor = NewProcessor(registry, new ExistingFileSystem(path),
            new FixedProbe(ExclusiveProbeResult.Available), runner, new RecordingLog());
        var oldCompletion = processor.HandleAsync(oldCommand!, CancellationToken.None);
        await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(registry.Register(path, DateTimeOffset.UtcNow));
        var newRevision = registry.States[path].Revision;
        runner.Release.TrySetResult(new ProcessResult(0));
        await oldCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(newRevision, registry.States[path].Revision);
        Assert.True(registry.TryDequeue(out var newCommand));
        Assert.Equal(newRevision, newCommand!.Revision);
        Assert.True(registry.IsFresh(newCommand));
    }

    private sealed class HeldCompletionRunner : IProcessRunner
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ProcessResult> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false)
        {
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    private static void AssertStreamFixtureLog(List<string> messages, string inputPath, int exitCode)
    {
        Assert.Equal($"Converting {Path.GetFullPath(inputPath)}...", messages[0]);
        Assert.Equal(exitCode == 0 ? "Converted" : $"Failed {exitCode}", messages[1]);
        if (exitCode == 0) Assert.Equal(2, messages.Count);
        else
        {
            Assert.Equal(4, messages.Count);
            Assert.StartsWith(new string('o', 4096), messages[2], StringComparison.Ordinal);
            Assert.Equal("Converter standard error was truncated.", messages[3]);
        }
    }

    private static FileCommandProcessor NewProcessor(FileObservationRegistry registry, IFileSystem fileSystem,
        IExclusiveFileProbe probe, IProcessRunner runner, ILogSink log)
    {
        var configurationPath = Path.Combine(Path.GetTempPath(), $"gfwdog-{Guid.NewGuid():N}.json");
        File.WriteAllText(configurationPath, "{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
        try
        {
            var configuration = ConverterConfiguration.LoadFile(configurationPath);
            return new FileCommandProcessor(registry, fileSystem, probe, runner, configuration,
                Path.GetTempPath(), Path.GetTempPath(), log);
        }
        finally { File.Delete(configurationPath); }
    }

    private static FileObservationRegistry NewRegistry(FakeClock clock) =>
        new(new FixedUtcClock(), clock);

    private sealed class FixedUtcClock : IClock
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;
    }

    private sealed class MutableUtcClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now { get; set; } = now;
    }

    private sealed class FakeClock : IMonotonicClock
    {
        public TimeSpan Elapsed { get; set; }
    }

    private sealed class FakeDelay(FakeClock clock, Action? afterDelay = null) : IMonotonicDelay
    {
        public List<TimeSpan> Requested { get; } = [];

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requested.Add(delay);
            clock.Elapsed += delay;
            afterDelay?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingDelay : IMonotonicDelay
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ExistingFileSystem(string? existingPath) : IFileSystem
    {
        public bool FileExists(string path) => path == existingPath;
        public Stream OpenRead(string path) => throw new NotSupportedException();
    }

    private sealed class FixedProbe(ExclusiveProbeResult result, Action? afterProbe = null) : IExclusiveFileProbe
    {
        public ExclusiveProbeResult Probe(string path) { afterProbe?.Invoke(); return result; }
    }

    private sealed class RecordingProbe(ExclusiveProbeResult result) : IExclusiveFileProbe
    {
        public int CallCount { get; private set; }

        public ExclusiveProbeResult Probe(string path)
        {
            CallCount++;
            return result;
        }
    }

    private sealed class SequenceProbe(params ExclusiveProbeResult[] results) : IExclusiveFileProbe
    {
        private int _index;
        public int CallCount => _index;
        public ExclusiveProbeResult Probe(string path) => results[Math.Min(_index++, results.Length - 1)];
    }

    private sealed class RecordingRunner(Action? duringRun = null) : IProcessRunner
    {
        public string? Executable { get; private set; }
        public string? Arguments { get; private set; }
        public string? WorkingDirectory { get; private set; }
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false)
        {
            duringRun?.Invoke();
            Executable = executable;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
            return Task.FromResult(new ProcessResult(0));
        }
    }

    private sealed class FailOnceRunner : IProcessRunner
    {
        private bool _failed;
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false)
        {
            if (!_failed)
            {
                _failed = true;
                throw new InvalidOperationException("synthetic launch failure");
            }
            return Task.FromResult(new ProcessResult(0));
        }
    }

    private sealed class ExitCodeRunner(int exitCode) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false) =>
            Task.FromResult(new ProcessResult(exitCode));
    }

    private sealed class ErrorOutputRunner(int exitCode) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false) =>
            Task.FromResult(new ProcessResult(exitCode, "Ошибка\nsecond\n", true));
    }

    private sealed class ExceptionRunner(Exception exception) : IProcessRunner
    {
        public int CallCount { get; private set; }
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false)
        {
            CallCount++;
            return Task.FromException<ProcessResult>(exception);
        }
    }

    private sealed class CancelingRunner(CancellationTokenSource cancellation) : IProcessRunner
    {
        public int CallCount { get; private set; }
        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false)
        {
            CallCount++;
            cancellation.Cancel();
            return Task.FromCanceled<ProcessResult>(cancellationToken);
        }
    }

    private sealed class RecordingLog : ILogSink
    {
        public List<string> Messages { get; } = [];
        public void Write(string message) => Messages.Add(message);
    }
}
