using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class ScanRequestProducerTests
{
    [Fact]
    public async Task Startup_completion_follows_the_scan_not_its_request()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var producer = new ScanRequestProducer(async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return EmptyResult();
        }, NewRoot());
        producer.StartupScanCompleted += () => completed.TrySetResult();
        Assert.True(producer.RequestStartupScan());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(completed.Task.IsCompleted);
        release.TrySetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Repeated_request_does_not_start_parallel_or_duplicate_scan()
    {
        var root = NewRoot();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var active = 0;
        var maxActive = 0;
        await using var producer = new ScanRequestProducer(async (path, token) =>
        {
            Interlocked.Increment(ref calls);
            var now = Interlocked.Increment(ref active);
            Interlocked.Exchange(ref maxActive, Math.Max(maxActive, now));
            started.TrySetResult();
            try { await release.Task.WaitAsync(token); return EmptyResult(); }
            finally { Interlocked.Decrement(ref active); }
        }, root);

        Assert.True(producer.RequestSubtreeScan(Path.Combine(root, "area")));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(producer.RequestSubtreeScan(Path.Combine(root, "area")));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(1, Volatile.Read(ref maxActive));

        release.TrySetResult();
        await producer.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Nested_subtree_requested_during_parent_scan_is_queued_and_scanned()
    {
        var root = NewRoot();
        var parent = Path.Combine(root, "parent");
        var child = Path.Combine(parent, "new", "nested");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new List<string?>();
        var active = 0;
        var maxActive = 0;
        var calls = 0;
        await using var producer = new ScanRequestProducer(async (path, token) =>
        {
            lock (observed) observed.Add(path);
            Interlocked.Increment(ref calls);
            var now = Interlocked.Increment(ref active);
            Interlocked.Exchange(ref maxActive, Math.Max(maxActive, now));
            try
            {
                if (path == parent) { started.TrySetResult(); await release.Task.WaitAsync(token); }
                return EmptyResult();
            }
            finally { Interlocked.Decrement(ref active); }
        }, root);

        Assert.True(producer.RequestSubtreeScan(parent));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(producer.RequestSubtreeScan(child));
        Assert.False(producer.RequestSubtreeScan(child));
        release.TrySetResult();
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2);
        await producer.DisposeAsync();

        Assert.Equal([parent, child], observed);
        Assert.Equal(1, maxActive);
    }

    [Fact]
    public async Task Cancellation_terminates_producer_and_discards_pending_scans()
    {
        var root = NewRoot();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var producer = new ScanRequestProducer(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return EmptyResult();
        }, root, cancellation.Token);

        producer.RequestSubtreeScan(Path.Combine(root, "active"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        producer.RequestSubtreeScan(Path.Combine(root, "queued"));
        cancellation.Cancel();
        await producer.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(producer.RequestStartupScan());
        Assert.Equal(1, Volatile.Read(ref calls));
        await producer.DisposeAsync();
    }

    [Fact]
    public async Task Unexpected_scan_failure_is_observable_through_completion_without_restarting()
    {
        var root = NewRoot();
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new ScanRequestProducer(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await fail.Task.WaitAsync(token);
            throw new InvalidOperationException("unexpected scan failure");
        }, root);

        Assert.True(producer.RequestStartupScan());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fail.TrySetResult();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => producer.Completion);
        Assert.Equal("unexpected scan failure", failure.Message);
        Assert.False(producer.RequestSubtreeScan(Path.Combine(root, "later")));
        Assert.Equal(1, Volatile.Read(ref calls));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await producer.DisposeAsync());
    }

    private static FileTreeScanResult EmptyResult() => new(Array.Empty<ScanAreaResult>());
    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "gfwdog-scan-producer", Guid.NewGuid().ToString("N"));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("The queued scan did not start in time.");
            await Task.Delay(10);
        }
    }
}
