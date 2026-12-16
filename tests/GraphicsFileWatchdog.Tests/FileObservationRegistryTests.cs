using System.Collections.Concurrent;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class FileObservationRegistryTests
{
    [Fact]
    public async Task Concurrent_producers_publish_every_observation_with_unique_revisions_and_fifo_commands()
    {
        const int producerCount = 8;
        const int observationsPerProducer = 250;
        var utc = new FixedClock(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var monotonic = new FixedMonotonicClock(TimeSpan.FromSeconds(10));
        var registry = new FileObservationRegistry(utc, monotonic);
        var accepted = new ConcurrentBag<(string Path, long Revision)>();

        await Task.WhenAll(Enumerable.Range(0, producerCount).Select(producer => Task.Run(() =>
        {
            for (var index = 0; index < observationsPerProducer; index++)
            {
                var path = $"C:\\watched\\{producer}-{index}.raw";
                Assert.True(registry.Register(path, utc.Now));
                accepted.Add((path, registry.States[path].Revision));
            }
        })));

        var commands = new List<FileCommand>();
        while (registry.TryDequeue(out var command))
            commands.Add(command!);

        Assert.Equal(producerCount * observationsPerProducer, commands.Count);
        Assert.Equal(commands.Count, commands.Select(command => command.Revision).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, commands.Count).Select(value => (long)value), commands.Select(command => command.Revision));
        Assert.Equal(commands.Count, registry.States.Count);
        Assert.All(commands, command => Assert.Equal(command.Revision, registry.States[command.Path].Revision));
        Assert.Equal(commands.Select(command => command.Path), accepted.Select(item => item.Path).OrderBy(path => commands.FindIndex(command => command.Path == path)));
        Assert.All(commands, command =>
        {
            Assert.Equal(utc.Now, command.CreatedUtc);
            Assert.Equal(monotonic.Elapsed + FileObservationRegistry.Debounce, command.EligibleAt);
        });

        var samePath = new FileObservationRegistry(utc, monotonic);
        samePath.Register("C:\\same.raw", utc.Now);
        samePath.Register("C:\\same.raw", utc.Now);
        var revisions = new List<long>();
        while (samePath.TryDequeue(out var command))
            revisions.Add(command!.Revision);
        Assert.Equal([1L, 2L], revisions);
    }

    [Fact]
    public async Task Work_signal_is_level_triggered_for_publications_before_and_after_waiting()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));

        Assert.True(registry.Register("C:\\before.raw", now));
        Assert.True(await registry.WaitForWorkAsync(CancellationToken.None));
        Assert.True(registry.TryDequeue(out var first));
        Assert.Equal("C:\\before.raw", first!.Path);

        var waiting = registry.WaitForWorkAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        Assert.True(registry.Register("C:\\after.raw", now));
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(registry.TryDequeue(out var second));
        Assert.Equal("C:\\after.raw", second!.Path);
        var idleWait = registry.WaitForWorkAsync(CancellationToken.None);
        Assert.False(idleWait.IsCompleted);
        registry.BeginShutdown();
        Assert.False(await idleWait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Publication_between_empty_check_and_wait_signal_setup_is_not_lost()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var queue = new BlockingEmptyQueue();
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero), null, queue);
        var waiting = Task.Run(() => registry.WaitForWorkAsync(CancellationToken.None));
        await queue.EmptyCheckEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var publication = Task.Run(() => registry.Register("C:\\boundary.raw", now));
        queue.ReleaseEmptyCheck.TrySetResult();

        Assert.True(await publication.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(registry.TryDequeue(out var command));
        Assert.Equal("C:\\boundary.raw", command!.Path);
        registry.BeginShutdown();
    }

    [Fact]
    public async Task Cancelled_wait_does_not_cancel_registry_signal_and_shutdown_is_terminal()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));
        using var cancellation = new CancellationTokenSource();
        var canceledWait = registry.WaitForWorkAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);

        var nextWait = registry.WaitForWorkAsync(CancellationToken.None);
        Assert.False(nextWait.IsCompleted);
        registry.BeginShutdown();
        Assert.False(await nextWait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await registry.WaitForWorkAsync(CancellationToken.None));
        Assert.False(registry.Register("C:\\late.raw", now));
        Assert.Equal(0, registry.DiscardPendingCommands());
        Assert.False(await registry.WaitForWorkAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Discard_pending_commands_wakes_waiter_and_never_reopens_signal()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));
        var waiting = registry.WaitForWorkAsync(CancellationToken.None);

        Assert.Equal(0, registry.DiscardPendingCommands());
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await registry.WaitForWorkAsync(CancellationToken.None));
        Assert.False(registry.TryPublishLockRetry(new FileCommand("C:\\x.raw", 1, now, TimeSpan.Zero, TimeSpan.Zero)));
    }

    [Fact]
    public async Task Lock_retry_publication_wakes_an_idle_waiter()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var monotonic = new MutableMonotonicClock(TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), monotonic);
        Assert.True(registry.Register("C:\\locked.raw", now));
        Assert.True(registry.TryDequeue(out var command));
        var waiting = registry.WaitForWorkAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        monotonic.Elapsed = TimeSpan.FromSeconds(4);
        Assert.True(registry.TryPublishLockRetry(command!));
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(registry.TryDequeue(out var retry));
        Assert.Equal(command!.Revision, retry!.Revision);
        Assert.Equal(TimeSpan.FromSeconds(6), retry.EligibleAt);
        registry.BeginShutdown();
    }

    [Fact]
    public async Task Shutdown_and_publication_race_has_one_atomic_terminal_outcome()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));
            using var barrier = new Barrier(2);
            var publication = Task.Run(() =>
            {
                barrier.SignalAndWait();
                return registry.Register("C:\\raced.raw", now);
            });
            var shutdown = Task.Run(() =>
            {
                barrier.SignalAndWait();
                registry.BeginShutdown();
            });
            await Task.WhenAll(publication, shutdown).WaitAsync(TimeSpan.FromSeconds(5));
            var wasPublished = await publication;

            Assert.False(await registry.WaitForWorkAsync(CancellationToken.None));
            Assert.Equal(wasPublished, registry.TryDequeue(out _));
            Assert.False(registry.Register("C:\\after-terminal.raw", now));
            Assert.False(registry.TryDequeue(out _));
        }
    }

    [Fact]
    public async Task Shutdown_and_retry_publication_race_has_one_atomic_terminal_outcome()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));
            Assert.True(registry.Register("C:\\retry-race.raw", now));
            Assert.True(registry.TryDequeue(out var original));
            using var barrier = new Barrier(2);
            var publication = Task.Run(() =>
            {
                barrier.SignalAndWait();
                return registry.TryPublishLockRetry(original!);
            });
            var shutdown = Task.Run(() =>
            {
                barrier.SignalAndWait();
                registry.BeginShutdown();
            });

            await Task.WhenAll(publication, shutdown).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await registry.WaitForWorkAsync(CancellationToken.None));
            Assert.Equal(await publication, registry.TryDequeue(out _));
            Assert.False(registry.TryPublishLockRetry(original!));
            Assert.False(registry.TryDequeue(out _));
        }
    }

    [Fact]
    public async Task Shutdown_waits_for_in_progress_retry_publication_then_rejects_later_retry()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var queue = new BlockingRetryQueue();
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero), null, queue);
        Assert.True(registry.Register("C:\\controlled-retry.raw", now));
        Assert.True(registry.TryDequeue(out var original));

        var retry = Task.Run(() => registry.TryPublishLockRetry(original!));
        await queue.RetryEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shutdown = Task.Run(registry.BeginShutdown);
        Assert.False(shutdown.IsCompleted);

        queue.ReleaseRetryEnqueue.TrySetResult();
        Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(5)));
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(registry.TryPublishLockRetry(original!));
        Assert.True(registry.TryDequeue(out var publishedRetry));
        Assert.Equal(original!.Revision, publishedRetry!.Revision);
        Assert.False(await registry.WaitForWorkAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Normal_registration_queue_rejection_is_observable_and_rolls_back_state()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero),
            null, new RejectingQueue());

        var failure = Assert.Throws<InvalidOperationException>(() => registry.Register("C:\\rejected.raw", now));

        Assert.Contains("rejected a command during normal operation", failure.Message, StringComparison.Ordinal);
        Assert.Empty(registry.States);
        Assert.False(registry.TryDequeue(out _));
    }

    [Fact]
    public async Task Normal_retry_queue_rejection_propagates_and_does_not_remove_fresh_state()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var queue = new RejectAfterFirstQueue();
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero), null, queue);
        Assert.True(registry.Register("C:\\retry.raw", now));
        Assert.True(registry.TryDequeue(out var command));
        using var cancellation = new CancellationTokenSource();
        var idleWait = registry.WaitForWorkAsync(cancellation.Token);

        var failure = Assert.Throws<InvalidOperationException>(() => registry.TryPublishLockRetry(command!));

        Assert.Contains("rejected a lock-retry command during normal operation", failure.Message, StringComparison.Ordinal);
        Assert.True(registry.IsFresh(command!));
        Assert.False(registry.TryDequeue(out _));
        Assert.False(idleWait.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idleWait);
        registry.BeginShutdown();
    }

    [Fact]
    public void Normal_registration_rejection_restores_prior_state_and_keeps_revision_sequence_monotonic()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var queue = new RejectAfterFirstQueue();
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero), null, queue);
        Assert.True(registry.Register("C:\\same.raw", now));
        Assert.True(registry.TryDequeue(out var accepted));
        var priorState = registry.States["C:\\same.raw"];

        Assert.Throws<InvalidOperationException>(() => registry.Register("C:\\same.raw", now));
        var rejectedRevision = queue.RejectedCommand!.Revision;

        Assert.Equal(priorState, registry.States["C:\\same.raw"]);
        Assert.True(registry.IsFresh(accepted!));
        Assert.False(registry.TryDequeue(out _));

        Assert.True(registry.Register("C:\\same.raw", now));
        var subsequentState = registry.States["C:\\same.raw"];
        Assert.True(registry.TryDequeue(out var subsequent));
        Assert.Equal(subsequentState.Revision, subsequent!.Revision);
        Assert.True(accepted!.Revision < rejectedRevision);
        Assert.True(rejectedRevision < subsequent!.Revision);
        Assert.False(registry.TryDequeue(out _));
    }

    [Fact]
    public async Task Registration_started_after_shutdown_is_rejected_without_state_or_queue_publication()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));
        registry.BeginShutdown();
        using var start = new Barrier(9);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(() =>
        {
            start.SignalAndWait();
            return registry.Register($"C:\\late-{index}.raw", now);
        })).Append(Task.Run(() => { start.SignalAndWait(); return true; })));

        Assert.All(results.Take(8), Assert.False);
        Assert.Empty(registry.States);
        Assert.False(registry.TryDequeue(out _));
    }

    [Fact]
    public async Task Removal_cannot_split_state_and_command_publication_and_recreation_gets_new_revision()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var queue = new BlockingFirstEnqueueQueue();
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero), null, queue);
        const string path = "C:\\atomic.raw";
        var registration = Task.Run(() => registry.Register(path, now));
        await queue.EnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var removal = Task.Run(() => registry.RemovePathOrSubtree(path));
        Assert.False(removal.IsCompleted);

        queue.ReleaseEnqueue.TrySetResult();
        Assert.True(await registration.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, await removal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(registry.TryDequeue(out var removedCommand));
        Assert.Empty(registry.States);

        Assert.True(registry.Register(path, now));
        Assert.True(registry.TryDequeue(out var recreated));
        Assert.True(recreated!.Revision > removedCommand!.Revision);
        Assert.False(registry.IsFresh(removedCommand));
        Assert.True(registry.IsFresh(recreated));
    }

    [Fact]
    public void Future_timestamp_is_capped_and_shutdown_rejects_later_registration()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));

        Assert.True(registry.Register("C:\\future.raw", now.AddDays(1)));
        Assert.Equal(now, registry.States["C:\\future.raw"].LastWriteUtc);
        registry.BeginShutdown();
        Assert.False(registry.Register("C:\\later.raw", now));
    }

    [Fact]
    public void Shutdown_discards_backlog_and_allows_in_flight_revision_cleanup()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new FileObservationRegistry(new FixedClock(now), new FixedMonotonicClock(TimeSpan.Zero));
        registry.Register("C:\\one.raw", now);
        registry.Register("C:\\two.raw", now);
        Assert.True(registry.TryDequeue(out var inFlight));

        Assert.Equal(1, registry.DiscardPendingCommands());
        Assert.Empty(registry.States);
        Assert.False(registry.TryRemove(inFlight!.Path, inFlight.Revision));
        Assert.False(registry.Register("C:\\late.raw", now));
        Assert.False(registry.TryDequeue(out _));
        Assert.Equal(0, registry.DiscardPendingCommands());
    }

    [Fact]
    public void Stale_completion_and_removal_do_not_affect_recreated_state_or_queue()
    {
        var utc = new FixedClock(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new FileObservationRegistry(utc, new FixedMonotonicClock(TimeSpan.Zero));
        Assert.True(registry.Register("C:\\watch\\a.raw", utc.Now));
        Assert.True(registry.TryDequeue(out var oldCommand));
        Assert.True(registry.RemovePathOrSubtree("C:\\watch\\a.raw") == 1);
        Assert.Empty(registry.States);
        Assert.True(registry.Register("C:\\watch\\a.raw", utc.Now));

        Assert.False(registry.TryRemove(oldCommand!.Path, oldCommand.Revision));
        Assert.False(registry.TryPublishLockRetry(oldCommand));
        Assert.True(registry.TryDequeue(out var newCommand));
        var current = newCommand!;
        Assert.True(registry.TryClaim(current));
        Assert.False(registry.TryRemove(current.Path, oldCommand.Revision));
        Assert.Equal(current.Revision, registry.States[current.Path].Revision);
    }

    [Fact]
    public void Lock_retry_keeps_revision_and_gets_new_timestamps_and_subtree_boundaries()
    {
        var utc = new MutableClock(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var monotonic = new MutableMonotonicClock(TimeSpan.FromSeconds(1));
        var registry = new FileObservationRegistry(utc, monotonic);
        registry.Register("C:\\watch\\child\\a.raw", utc.Now);
        registry.Register("C:\\watch\\childish\\b.raw", utc.Now);
        Assert.True(registry.TryDequeue(out var original));
        Assert.True(registry.TryDequeue(out _));

        utc.Now = utc.Now.AddSeconds(3);
        monotonic.Elapsed += TimeSpan.FromSeconds(3);
        Assert.True(registry.TryPublishLockRetry(original!));
        Assert.True(registry.TryDequeue(out var retry));
        Assert.Equal(original!.Revision, retry!.Revision);
        Assert.Equal(utc.Now, retry.CreatedUtc);
        Assert.Equal(monotonic.Elapsed, retry.CreatedAt);
        Assert.Equal(monotonic.Elapsed + FileObservationRegistry.Debounce, retry.EligibleAt);
        Assert.Equal(1, registry.RemovePathOrSubtree("C:\\watch\\child"));
        Assert.Single(registry.States);
        Assert.False(registry.IsFresh(retry));
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now { get; } = now;
    }

    private sealed class FixedMonotonicClock(TimeSpan elapsed) : IMonotonicClock
    {
        public TimeSpan Elapsed { get; } = elapsed;
    }

    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now { get; set; } = now;
    }

    private sealed class MutableMonotonicClock(TimeSpan elapsed) : IMonotonicClock
    {
        public TimeSpan Elapsed { get; set; } = elapsed;
    }

    private sealed class RejectingQueue : IObservationCommandQueue
    {
        public bool IsEmpty => true;
        public void Enqueue(FileCommand command) => throw new InvalidOperationException("synthetic queue rejection");
        public bool TryDequeue(out FileCommand? command) { command = null; return false; }
    }

    private sealed class RejectAfterFirstQueue : IObservationCommandQueue
    {
        private readonly Queue<FileCommand> _commands = new();
        private int _enqueueCount;
        public FileCommand? RejectedCommand { get; private set; }
        public bool IsEmpty => _commands.Count == 0;
        public void Enqueue(FileCommand command)
        {
            if (Interlocked.Increment(ref _enqueueCount) == 2)
            {
                RejectedCommand = command;
                throw new InvalidOperationException("synthetic retry queue rejection");
            }
            _commands.Enqueue(command);
        }
        public bool TryDequeue(out FileCommand? command)
        {
            var found = _commands.TryDequeue(out var value);
            command = value;
            return found;
        }
    }

    private sealed class BlockingFirstEnqueueQueue : IObservationCommandQueue
    {
        private readonly Queue<FileCommand> _commands = new();
        private int _enqueueCount;
        public TaskCompletionSource EnqueueEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEmpty => _commands.Count == 0;
        public void Enqueue(FileCommand command)
        {
            if (Interlocked.Increment(ref _enqueueCount) == 1)
            {
                EnqueueEntered.TrySetResult();
                ReleaseEnqueue.Task.GetAwaiter().GetResult();
            }
            _commands.Enqueue(command);
        }
        public bool TryDequeue(out FileCommand? command)
        {
            var found = _commands.TryDequeue(out var value);
            command = value;
            return found;
        }
    }

    private sealed class BlockingEmptyQueue : IObservationCommandQueue
    {
        private readonly Queue<FileCommand> _commands = new();
        public TaskCompletionSource EmptyCheckEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEmptyCheck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEmpty
        {
            get
            {
                EmptyCheckEntered.TrySetResult();
                ReleaseEmptyCheck.Task.GetAwaiter().GetResult();
                return _commands.Count == 0;
            }
        }
        public void Enqueue(FileCommand command) => _commands.Enqueue(command);
        public bool TryDequeue(out FileCommand? command)
        {
            var found = _commands.TryDequeue(out var value);
            command = value;
            return found;
        }
    }

    private sealed class BlockingRetryQueue : IObservationCommandQueue
    {
        private readonly Queue<FileCommand> _commands = new();
        private int _enqueueCount;
        public TaskCompletionSource RetryEnqueueEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRetryEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEmpty => _commands.Count == 0;
        public void Enqueue(FileCommand command)
        {
            if (Interlocked.Increment(ref _enqueueCount) == 2)
            {
                RetryEnqueueEntered.TrySetResult();
                ReleaseRetryEnqueue.Task.GetAwaiter().GetResult();
            }
            _commands.Enqueue(command);
        }
        public bool TryDequeue(out FileCommand? command)
        {
            var found = _commands.TryDequeue(out var value);
            command = value;
            return found;
        }
    }
}
