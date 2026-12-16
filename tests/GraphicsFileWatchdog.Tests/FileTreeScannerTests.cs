using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class FileTreeScannerTests
{
    [Fact]
    public async Task Physical_scan_registers_mapped_files_in_ordinary_nested_directories()
    {
        using var fixture = new DirectoryFixture();
        var rootFile = fixture.Write("root.puml");
        var nestedFile = fixture.Write(Path.Combine("nested", "child.PUML"));
        fixture.Write("ignored.txt");
        var deepFile = fixture.Write(Path.Combine("a", "b", "inside.puml"));

        var registry = fixture.NewRegistry();
        var result = await fixture.NewScanner(registry).ScanAsync();

        Assert.True(result.IsComplete);
        var expected = new[] { rootFile, nestedFile, deepFile };
        Assert.Equal(expected.Select(Path.GetFullPath).OrderBy(p => p), registry.States.Keys.OrderBy(p => p));
    }

    [Fact]
    public async Task Physical_scan_includes_files_at_depth_15_but_does_not_traverse_depth_16()
    {
        using var fixture = new DirectoryFixture();
        var atLimit = fixture.Write(Path.Combine(Enumerable.Repeat("a", 15).ToArray().Append("at-limit.puml").ToArray()));
        var belowLimit = fixture.Write(Path.Combine(Enumerable.Repeat("b", 16).ToArray().Append("below-limit.puml").ToArray()));
        var registry = fixture.NewRegistry();

        var result = await fixture.NewScanner(registry).ScanAsync();

        Assert.True(result.IsComplete);
        Assert.Equal([Path.GetFullPath(atLimit)], registry.States.Keys);
    }

    [Fact]
    public async Task Subtree_scan_keeps_depth_budget_relative_to_watched_root()
    {
        using var fixture = new DirectoryFixture();
        var subtree = Path.Combine(Enumerable.Repeat("a", 14).ToArray());
        var atLimit = fixture.Write(Path.Combine(subtree, "b", "at-limit.puml"));
        fixture.Write(Path.Combine(subtree, "b", "c", "below-limit.puml"));
        var registry = fixture.NewRegistry();

        var result = await fixture.NewScanner(registry).ScanAsync(Path.Combine(fixture.Root, subtree));

        Assert.True(result.IsComplete);
        Assert.Equal([Path.GetFullPath(atLimit)], registry.States.Keys);
    }

    [Fact]
    public async Task Descendants_created_while_subtree_is_being_enumerated_are_discovered()
    {
        using var fixture = new DirectoryFixture();
        var subtree = Path.Combine(fixture.Root, "new-tree");
        Directory.CreateDirectory(subtree);
        var tree = new BlockingDirectoryTree(subtree);
        var registry = fixture.NewRegistry();
        var scan = fixture.NewScanner(registry, tree).ScanAsync(subtree);
        string mapped;
        FileTreeScanResult result;
        try
        {
            await tree.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            mapped = fixture.Write(Path.Combine("new-tree", "nested", "during-scan.puml"));
            fixture.Write(Path.Combine("new-tree", "nested", "ignored.txt"));
        }
        finally { tree.Release.TrySetResult(); }
        result = await scan.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsComplete);
        Assert.Equal([Path.GetFullPath(mapped)], registry.States.Keys);
    }

    [Fact]
    public async Task Subtree_scan_at_depth_16_does_not_enumerate_or_register_files()
    {
        using var fixture = new DirectoryFixture();
        var subtree = Path.Combine(Enumerable.Repeat("d", 16).ToArray());
        var deepFile = fixture.Write(Path.Combine(subtree, "direct.puml"));
        var registry = fixture.NewRegistry();

        var result = await fixture.NewScanner(registry).ScanAsync(Path.Combine(fixture.Root, subtree));

        Assert.True(result.IsComplete);
        Assert.Empty(result.Areas);
        Assert.DoesNotContain(Path.GetFullPath(deepFile), registry.States.Keys);
    }

    [Fact]
    public async Task Physical_subtree_scan_is_bounded_to_requested_descendant()
    {
        using var fixture = new DirectoryFixture();
        var selected = fixture.Write(Path.Combine("sub", "selected.puml"));
        fixture.Write("elsewhere.puml");
        var registry = fixture.NewRegistry();
        var result = await fixture.NewScanner(registry).ScanAsync(Path.Combine(fixture.Root, "sub"));
        Assert.True(result.IsComplete);
        Assert.Equal([Path.GetFullPath(selected)], registry.States.Keys);
    }

    [Fact]
    public async Task Access_failure_is_recorded_and_siblings_are_still_scanned()
    {
        using var fixture = new DirectoryFixture();
        var blocked = Path.Combine(fixture.Root, "blocked");
        var sibling = Path.Combine(fixture.Root, "sibling");
        Directory.CreateDirectory(blocked);
        Directory.CreateDirectory(sibling);
        var file = fixture.Write(Path.Combine("sibling", "ok.puml"));
        var tree = new FaultingTree(blocked);
        var registry = fixture.NewRegistry();
        var result = await fixture.NewScanner(registry, tree).ScanAsync();
        Assert.False(result.IsComplete);
        Assert.Contains(result.Areas, area => area.Path == blocked && area.Status == ScanAreaStatus.Inaccessible);
        Assert.Contains(Path.GetFullPath(file), registry.States.Keys);
    }

    [Fact]
    public async Task Recovery_removes_only_confirmed_absence_and_keeps_inaccessible_state()
    {
        using var fixture = new DirectoryFixture();
        var old = Path.Combine(fixture.Root, "gone.puml");
        var inaccessibleFile = Path.Combine(fixture.Root, "blocked", "hidden.puml");
        Directory.CreateDirectory(Path.GetDirectoryName(inaccessibleFile)!);
        var registry = fixture.NewRegistry();
        registry.Register(old, DateTimeOffset.UtcNow);
        registry.Register(inaccessibleFile, DateTimeOffset.UtcNow);

        var result = await fixture.NewScanner(registry, new FaultingTree(Path.Combine(fixture.Root, "blocked"))).RecoverAsync();

        Assert.False(result.IsComplete);
        Assert.DoesNotContain(old, registry.States.Keys);
        Assert.Contains(inaccessibleFile, registry.States.Keys);
    }

    [Fact]
    public async Task Recovery_reregisters_matching_file_even_when_it_was_already_observed()
    {
        using var fixture = new DirectoryFixture();
        var file = fixture.Write("already-seen.puml");
        var registry = fixture.NewRegistry();
        registry.Register(file, DateTimeOffset.UtcNow);
        var revisionBefore = registry.States[file].Revision;

        await fixture.NewScanner(registry).RecoverAsync();

        Assert.True(registry.States[file].Revision > revisionBefore);
    }

    [Fact]
    public async Task Recovery_does_not_remove_revision_observed_after_snapshot()
    {
        using var fixture = new DirectoryFixture();
        var path = Path.Combine(fixture.Root, "raced.puml");
        var registry = fixture.NewRegistry();
        Assert.True(registry.Register(path, DateTimeOffset.UtcNow));
        var oldRevision = registry.States[path].Revision;
        var tree = new BlockingTree();
        var recovery = fixture.NewScanner(registry, tree).RecoverAsync();
        await tree.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(registry.Register(path, DateTimeOffset.UtcNow));
        var newRevision = registry.States[path].Revision;
        Assert.True(newRevision > oldRevision);
        tree.Release.TrySetResult();
        var result = await recovery;
        Assert.True(result.IsComplete);
        Assert.Equal(newRevision, registry.States[path].Revision);
        Assert.True(registry.TryDequeue(out _));
        Assert.True(registry.TryDequeue(out var latest));
        Assert.Equal(newRevision, latest!.Revision);
    }

    [Fact]
    public async Task Pending_full_recovery_subsumes_subtree_request_and_finds_gap_files()
    {
        using var fixture = new DirectoryFixture();
        var activePath = fixture.Write(Path.Combine("active", "known.puml"));
        var gapPath = fixture.Write("outside-active-subtree.puml");
        var registry = fixture.NewRegistry();
        var tree = new SequencedBlockingTree(3);
        var producer = new ScanRequestProducer(fixture.NewScanner(registry, tree), fixture.Root);
        try
        {
            Assert.True(producer.RequestSubtreeScan(Path.Combine(fixture.Root, "active")));
            await tree.Entered[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(producer.RequestSubtreeScan(Path.Combine(fixture.Root, "other")));
            Assert.True(producer.RequestRecoveryScan());

            tree.Release[0].TrySetResult();
            await tree.Entered[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, tree.MaximumActive);
            tree.Release[1].TrySetResult();
            await tree.Entered[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, tree.MaximumActive);
            tree.Release[2].TrySetResult();
            await tree.Completed[2].Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(3, tree.Enumerations);
            Assert.Equal(1, tree.MaximumActive);
            Assert.Contains(Path.GetFullPath(activePath), registry.States.Keys);
            Assert.Contains(Path.GetFullPath(gapPath), registry.States.Keys);
        }
        finally
        {
            tree.ReleaseAll();
            await producer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Recovery_requests_coalesce_while_one_serialized_scan_is_active()
    {
        using var fixture = new DirectoryFixture();
        var registry = fixture.NewRegistry();
        var tree = new SequencedBlockingTree(1);
        var producer = new ScanRequestProducer(fixture.NewScanner(registry, tree), fixture.Root);
        try
        {
            Assert.True(producer.RequestRecoveryScan());
            await tree.Entered[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(producer.RequestRecoveryScan());
            Assert.False(producer.RequestRecoveryScan());
            tree.Release[0].TrySetResult();
            await tree.Completed[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, tree.Enumerations);
            Assert.Equal(1, tree.MaximumActive);
        }
        finally
        {
            tree.ReleaseAll();
            await producer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Recovery_requested_during_active_ordinary_scan_runs_once_after_it_without_parallelism()
    {
        using var fixture = new DirectoryFixture();
        var registry = fixture.NewRegistry();
        var tree = new SequencedBlockingTree(2);
        var producer = new ScanRequestProducer(fixture.NewScanner(registry, tree), fixture.Root);
        try
        {
            Assert.True(producer.RequestStartupScan());
            await tree.Entered[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(producer.RequestRecoveryScan());
            Assert.False(producer.RequestRecoveryScan());

            tree.Release[0].TrySetResult();
            await tree.Entered[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, tree.MaximumActive);

            tree.Release[1].TrySetResult();
            await tree.Completed[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, tree.Enumerations);
            Assert.Equal(1, tree.MaximumActive);
        }
        finally
        {
            tree.ReleaseAll();
            await producer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Reparse_points_are_not_treated_as_ordinary_directories_or_regular_files()
    {
        using var fixture = new DirectoryFixture();
        var linkDirectory = Path.Combine(fixture.Root, "linked-directory");
        Directory.CreateDirectory(linkDirectory);
        var linkFile = fixture.Write("linked-file.puml");
        var regularFile = fixture.Write("regular.puml");
        var registry = fixture.NewRegistry();
        var tree = new ReparsePointTree(new PhysicalFileTree(), linkDirectory, linkFile);

        var result = await fixture.NewScanner(registry, tree).ScanAsync();

        Assert.True(result.IsComplete);
        Assert.DoesNotContain(Path.GetFullPath(linkFile), registry.States.Keys);
        Assert.Equal([Path.GetFullPath(regularFile)], registry.States.Keys);
        Assert.DoesNotContain(linkDirectory, tree.EnumeratedDirectories);
    }

    [Fact]
    public async Task Cancellation_stops_scan_and_root_outside_request_is_rejected()
    {
        using var fixture = new DirectoryFixture();
        var registry = fixture.NewRegistry();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.NewScanner(registry).ScanAsync(cancellationToken: cancellation.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => new FileTreeScanner(Path.Combine(fixture.Root, "nested"), Configuration(), registry)
            .ScanAsync(fixture.Root));
    }

    private sealed class DirectoryFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "GraphicsFileWatchdog-" + Guid.NewGuid().ToString("N"));
        public DirectoryFixture() => Directory.CreateDirectory(Root);

        public string Write(string relativePath)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture");
            return path;
        }

        public FileObservationRegistry NewRegistry() => new(new FixedClock(), new FixedMonotonicClock());
        public FileTreeScanner NewScanner(FileObservationRegistry registry, IFileTree? tree = null) => new(Root, Configuration(), registry, tree);
        public void Dispose() => Directory.Delete(Root, true);
    }

    private sealed class FaultingTree(string blocked) : IFileTree
    {
        private readonly PhysicalFileTree _physical = new();
        public IEnumerable<string> EnumerateFileSystemEntries(string directory) => string.Equals(directory, blocked, StringComparison.OrdinalIgnoreCase)
            ? throw new UnauthorizedAccessException("fixture denied") : _physical.EnumerateFileSystemEntries(directory);
        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(path);
        public DateTime GetLastWriteTimeUtc(string path) => _physical.GetLastWriteTimeUtc(path);
    }

    private sealed class BlockingTree : IFileTree
    {
        private readonly PhysicalFileTree _physical = new();
        public int Enumerations;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IEnumerable<string> EnumerateFileSystemEntries(string directory)
        {
            Interlocked.Increment(ref Enumerations);
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            return _physical.EnumerateFileSystemEntries(directory);
        }
        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(path);
        public DateTime GetLastWriteTimeUtc(string path) => _physical.GetLastWriteTimeUtc(path);
    }

    private sealed class BlockingDirectoryTree(string blockedDirectory) : IFileTree
    {
        private readonly PhysicalFileTree _physical = new();
        private int _blocked;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IEnumerable<string> EnumerateFileSystemEntries(string directory)
        {
            if (string.Equals(directory, blockedDirectory, StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                Entered.TrySetResult();
                Release.Task.GetAwaiter().GetResult();
            }
            return _physical.EnumerateFileSystemEntries(directory);
        }
        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(path);
        public DateTime GetLastWriteTimeUtc(string path) => _physical.GetLastWriteTimeUtc(path);
    }

    private sealed class SequencedBlockingTree(int barriers) : IFileTree
    {
        private readonly PhysicalFileTree _physical = new();
        private int _active;
        private int _enumerations;
        private int _maximumActive;
        public TaskCompletionSource[] Entered { get; } = Enumerable.Range(0, barriers)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        public TaskCompletionSource[] Release { get; } = Enumerable.Range(0, barriers)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        public TaskCompletionSource[] Completed { get; } = Enumerable.Range(0, barriers)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        public int Enumerations => Volatile.Read(ref _enumerations);
        public int MaximumActive => Volatile.Read(ref _maximumActive);

        public IEnumerable<string> EnumerateFileSystemEntries(string directory)
        {
            var index = Interlocked.Increment(ref _enumerations) - 1;
            var active = Interlocked.Increment(ref _active);
            UpdateMaximum(active);
            try
            {
                if (index < Entered.Length)
                {
                    Entered[index].TrySetResult();
                    Release[index].Task.GetAwaiter().GetResult();
                }
                return _physical.EnumerateFileSystemEntries(directory);
            }
            finally
            {
                if (index < Completed.Length)
                    Completed[index].TrySetResult();
                Interlocked.Decrement(ref _active);
            }
        }

        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(path);
        public DateTime GetLastWriteTimeUtc(string path) => _physical.GetLastWriteTimeUtc(path);
        public void ReleaseAll()
        {
            foreach (var release in Release) release.TrySetResult();
        }

        private void UpdateMaximum(int active)
        {
            while (true)
            {
                var previous = Volatile.Read(ref _maximumActive);
                if (active <= previous || Interlocked.CompareExchange(ref _maximumActive, active, previous) == previous)
                    return;
            }
        }
    }

    private sealed class ReparsePointTree(IFileTree physical, string linkDirectory, string linkFile) : IFileTree
    {
        public List<string> EnumeratedDirectories { get; } = [];

        public IEnumerable<string> EnumerateFileSystemEntries(string directory)
        {
            EnumeratedDirectories.Add(directory);
            if (string.Equals(directory, linkDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A reparse-point directory must not be traversed.");
            return physical.EnumerateFileSystemEntries(directory);
        }

        public FileAttributes GetAttributes(string path)
        {
            var attributes = physical.GetAttributes(path);
            return string.Equals(path, linkDirectory, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(path, linkFile, StringComparison.OrdinalIgnoreCase)
                ? attributes | FileAttributes.ReparsePoint
                : attributes;
        }

        public DateTime GetLastWriteTimeUtc(string path) => physical.GetLastWriteTimeUtc(path);
    }

    private static ConverterConfiguration Configuration()
    {
        var path = Path.Combine(Path.GetTempPath(), "gfwdog-config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{\"extensions\":{\"puml\":{\"exe\":\"java\",\"args\":\"%f\"}}}");
        try { return ConverterConfiguration.LoadFile(path); }
        finally { File.Delete(path); }
    }
    private sealed class FixedClock : IClock { public DateTimeOffset Now => DateTimeOffset.UtcNow; }
    private sealed class FixedMonotonicClock : IMonotonicClock { public TimeSpan Elapsed => TimeSpan.Zero; }
}
