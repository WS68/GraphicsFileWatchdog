using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class FileNotificationProcessorTests
{
    [Fact]
    public void File_events_register_mapped_files_and_delete_invalidates_without_retry()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "drawing.PUML");
        fixture.Processor(attributes: _ => FileAttributes.Normal).Process(FileNotificationKind.Created, path);
        var first = Assert.IsType<FileState>(fixture.Registry.States[Path.GetFullPath(path)]);
        fixture.Processor(attributes: _ => FileAttributes.Normal).Process(FileNotificationKind.Changed, path);
        Assert.True(fixture.Registry.States[Path.GetFullPath(path)].Revision > first.Revision);
        fixture.Processor().Process(FileNotificationKind.Deleted, path);
        Assert.Empty(fixture.Registry.States);
        Assert.True(fixture.Registry.TryDequeue(out _));
        Assert.True(fixture.Registry.TryDequeue(out _));
        Assert.False(fixture.Registry.TryDequeue(out _));
    }

    [Fact]
    public void Rename_invalidates_old_path_even_when_new_path_is_outside_root()
    {
        using var fixture = new Fixture();
        var oldPath = Path.Combine(fixture.Root, "old.puml");
        fixture.Registry.Register(Path.GetFullPath(oldPath), DateTimeOffset.UtcNow);
        fixture.Processor().Process(FileNotificationKind.Renamed, Path.Combine(Path.GetTempPath(), "outside.puml"), oldPath);
        Assert.Empty(fixture.Registry.States);
        Assert.True(fixture.Registry.TryDequeue(out var stale));
        Assert.Equal(Path.GetFullPath(oldPath), stale!.Path);
        Assert.False(fixture.Registry.IsFresh(stale));
    }

    [Fact]
    public void Rename_to_unmapped_path_invalidates_queued_old_work_without_deleting_output()
    {
        using var fixture = new Fixture();
        var oldPath = Path.GetFullPath(Path.Combine(fixture.Root, "nested", "old.puml"));
        var newPath = Path.Combine(fixture.Root, "nested", "old.txt");
        var output = Path.Combine(fixture.Root, "nested", "old.png");
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        File.WriteAllText(output, "preserve");
        fixture.Registry.Register(oldPath, fixture.Now);

        fixture.Processor(attributes: _ => FileAttributes.Normal).Process(FileNotificationKind.Renamed, newPath, oldPath);

        Assert.DoesNotContain(oldPath, fixture.Registry.States.Keys);
        Assert.True(fixture.Registry.TryDequeue(out var stale));
        Assert.Equal(oldPath, stale!.Path);
        Assert.False(fixture.Registry.IsFresh(stale));
        Assert.False(fixture.Registry.TryDequeue(out _));
        Assert.Equal("preserve", File.ReadAllText(output));
    }

    [Fact]
    public void Deletion_does_not_schedule_retry_or_delete_existing_output()
    {
        using var fixture = new Fixture();
        var input = Path.Combine(fixture.Root, "drawing.puml");
        var output = Path.Combine(fixture.Root, "drawing.png");
        fixture.Registry.Register(Path.GetFullPath(input), fixture.Now);
        Assert.True(fixture.Registry.TryDequeue(out _));
        File.WriteAllText(output, "existing output");

        fixture.Processor().Process(FileNotificationKind.Deleted, input);

        Assert.Empty(fixture.Registry.States);
        Assert.False(fixture.Registry.TryDequeue(out _));
        Assert.True(File.Exists(output));
        Assert.Equal("existing output", File.ReadAllText(output));
    }

    [Fact]
    public void Root_boundary_uses_path_segments_not_common_text_prefixes()
    {
        using var fixture = new Fixture();
        var sibling = fixture.Root + "-sibling";
        fixture.Processor(attributes: _ => FileAttributes.Normal).Process(FileNotificationKind.Created, Path.Combine(sibling, "outside.puml"));
        Assert.Empty(fixture.Registry.States);
    }

    [Fact]
    public void Deleting_sibling_prefix_directory_does_not_invalidate_root_descendants()
    {
        using var fixture = new Fixture();
        var sibling = fixture.Root + "-sibling";
        var retained = Path.Combine(fixture.Root, "child", "keep.puml");
        fixture.Registry.Register(Path.GetFullPath(retained), fixture.Now);

        fixture.Processor().Process(FileNotificationKind.Deleted, sibling);

        Assert.Contains(Path.GetFullPath(retained), fixture.Registry.States.Keys);
    }

    [Fact]
    public async Task Changed_directory_does_not_request_subtree_discovery()
    {
        using var fixture = new Fixture();
        var holdScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var producer = new ScanRequestProducer(async (_, _) =>
        {
            await holdScan.Task;
            return new FileTreeScanResult([]);
        }, fixture.Root);
        var directory = Path.Combine(fixture.Root, "existing");
        var processor = fixture.Processor(producer, directoryExists: _ => true);

        try
        {
            processor.Process(FileNotificationKind.Changed, directory);

            // A second request is accepted only if the notification did not already queue this subtree.
            Assert.True(producer.RequestSubtreeScan(directory));
            Assert.Empty(fixture.Registry.States);
            Assert.False(fixture.Registry.TryDequeue(out _));
        }
        finally { holdScan.TrySetResult(); }
    }

    [Theory]
    [InlineData(FileNotificationKind.Created)]
    [InlineData(FileNotificationKind.Renamed)]
    public async Task New_or_renamed_directory_requests_discovery(FileNotificationKind kind)
    {
        using var fixture = new Fixture();
        var requested = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var producer = new ScanRequestProducer((path, _) =>
        {
            requested.TrySetResult(path);
            return Task.FromResult(new FileTreeScanResult([]));
        }, fixture.Root);
        var directory = Path.Combine(fixture.Root, "new");
        fixture.Processor(producer, directoryExists: _ => true).Process(kind, directory,
            kind == FileNotificationKind.Renamed ? Path.Combine(fixture.Root, "old") : null);
        Assert.Equal(Path.GetFullPath(directory), await requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Changed_file_with_unchanged_timestamp_registers_new_revision()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "drawing.puml");
        var processor = fixture.Processor(attributes: _ => FileAttributes.Normal, lastWrite: _ => fixture.Now.UtcDateTime);
        processor.Process(FileNotificationKind.Created, path);
        var first = fixture.Registry.States[Path.GetFullPath(path)];
        processor.Process(FileNotificationKind.Changed, path);
        var second = fixture.Registry.States[Path.GetFullPath(path)];
        Assert.Equal(first.LastWriteUtc, second.LastWriteUtc);
        Assert.True(second.Revision > first.Revision);
    }

    [Fact]
    public async Task Directory_notification_queues_subtree_discovery_without_traversal_and_preserves_depth_budget()
    {
        using var fixture = new Fixture();
        var requested = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanCount = 0;
        await using var producer = new ScanRequestProducer((path, _) =>
        {
            Interlocked.Increment(ref scanCount);
            requested.TrySetResult(path);
            return holdScan.Task.ContinueWith(_ => new FileTreeScanResult([]), TaskScheduler.Default);
        }, fixture.Root);
        var isDirectory = false;
        var processor = fixture.Processor(producer, directoryExists: _ => isDirectory, attributes: _ => FileAttributes.Normal);
        var depth15 = Path.Combine(fixture.Root, Path.Combine(Enumerable.Repeat("d", 15).ToArray()));
        var oldDirectory = Path.Combine(fixture.Root, "old");
        fixture.Registry.Register(Path.Combine(oldDirectory, "descendant.puml"), fixture.Now);
        isDirectory = true;
        processor.Process(FileNotificationKind.Renamed, depth15, oldDirectory);
        Assert.DoesNotContain(Path.Combine(oldDirectory, "descendant.puml"), fixture.Registry.States.Keys);
        Assert.Equal(Path.GetFullPath(depth15), await requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        var tooDeep = Path.Combine(fixture.Root, Path.Combine(Enumerable.Repeat("d", 16).ToArray()));
        processor.Process(FileNotificationKind.Created, tooDeep);
        Assert.Equal(1, Volatile.Read(ref scanCount));
        Assert.Empty(fixture.Registry.States);
        holdScan.TrySetResult();
    }

    [Fact]
    public void File_notifications_register_only_mapped_paths_through_depth_15()
    {
        using var fixture = new Fixture();
        var processor = fixture.Processor(attributes: _ => FileAttributes.Normal);
        var atLimit = Path.Combine(fixture.Root, Path.Combine(Enumerable.Repeat("d", 15).ToArray()), "allowed.puml");
        var unmapped = Path.Combine(fixture.Root, Path.Combine(Enumerable.Repeat("u", 15).ToArray()), "ignored.txt");
        var tooDeep = Path.Combine(fixture.Root, Path.Combine(Enumerable.Repeat("x", 16).ToArray()), "excluded.puml");

        processor.Process(FileNotificationKind.Created, atLimit);
        processor.Process(FileNotificationKind.Created, unmapped);
        processor.Process(FileNotificationKind.Created, tooDeep);

        Assert.Equal([Path.GetFullPath(atLimit)], fixture.Registry.States.Keys);
    }

    [Fact]
    public void Case_only_rename_and_transient_metadata_failure_keep_new_observation()
    {
        using var fixture = new Fixture();
        var oldPath = Path.Combine(fixture.Root, "Drawing.puml");
        var newPath = Path.Combine(fixture.Root, "drawing.PUML");
        fixture.Registry.Register(Path.GetFullPath(oldPath), DateTimeOffset.UtcNow);
        var observedAt = fixture.Now;
        var processor = fixture.Processor(attributes: _ => throw new UnauthorizedAccessException("temporarily unavailable"),
            now: observedAt);
        processor.Process(FileNotificationKind.Renamed, newPath, oldPath);
        Assert.Contains(Path.GetFullPath(newPath), fixture.Registry.States.Keys);
        Assert.Equal(observedAt, fixture.Registry.States[Path.GetFullPath(newPath)].LastWriteUtc);
    }

    [Fact]
    public void Missing_mapped_file_and_unmapped_file_are_not_registered()
    {
        using var fixture = new Fixture();
        fixture.Processor(attributes: _ => throw new FileNotFoundException()).Process(FileNotificationKind.Created, Path.Combine(fixture.Root, "gone.puml"));
        fixture.Processor(attributes: _ => FileAttributes.Normal).Process(FileNotificationKind.Created, Path.Combine(fixture.Root, "ignored.txt"));
        Assert.Empty(fixture.Registry.States);
    }

    [Fact]
    public void Physical_file_creation_change_and_delete_are_classified_from_filesystem_metadata()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "physical.puml");
        File.WriteAllText(path, "first");
        var processor = fixture.Processor();
        processor.Process(FileNotificationKind.Created, path);
        var observed = fixture.Registry.States[Path.GetFullPath(path)];
        Assert.Equal(File.GetLastWriteTimeUtc(path) > fixture.Now.UtcDateTime ? fixture.Now.UtcDateTime : File.GetLastWriteTimeUtc(path),
            observed.LastWriteUtc.UtcDateTime);
        File.AppendAllText(path, " changed");
        processor.Process(FileNotificationKind.Changed, path);
        Assert.True(fixture.Registry.States[Path.GetFullPath(path)].Revision > observed.Revision);
        processor.Process(FileNotificationKind.Deleted, path);
        Assert.DoesNotContain(Path.GetFullPath(path), fixture.Registry.States.Keys);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "gfwdog-notifications-" + Guid.NewGuid().ToString("N"));
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public FileObservationRegistry Registry { get; }
        private readonly ScanRequestProducer _scans;
        public Fixture()
        {
            Registry = new FileObservationRegistry(new FixedClock(Now), new FixedMonotonicClock());
            Directory.CreateDirectory(Root);
            _scans = new ScanRequestProducer((_, _) => Task.FromResult(new FileTreeScanResult([])), Root);
        }

        public FileNotificationProcessor Processor(ScanRequestProducer? scans = null, Func<string, bool>? directoryExists = null,
            Func<string, DateTime>? lastWrite = null, Func<string, FileAttributes>? attributes = null, DateTimeOffset? now = null)
        {
            var configurationPath = Path.Combine(Root, "settings.json");
            File.WriteAllText(configurationPath, "{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f\"}}}");
            var configuration = ConverterConfiguration.LoadFile(configurationPath);
            scans ??= _scans;
            return new FileNotificationProcessor(Root, configuration, Registry, scans, new FixedClock(now ?? DateTimeOffset.UtcNow),
                directoryExists, lastWrite, attributes);
        }

        public void Dispose()
        {
            _scans.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(Root, true);
        }
    }

    private sealed class FixedClock(DateTimeOffset value) : IClock { public DateTimeOffset Now => value; }
    private sealed class FixedMonotonicClock : IMonotonicClock { public TimeSpan Elapsed => TimeSpan.Zero; }
}
