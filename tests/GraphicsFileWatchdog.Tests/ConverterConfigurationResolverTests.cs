using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class ConverterConfigurationResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gfwdog-resolver-" + Guid.NewGuid().ToString("N"));
    private readonly string _app;
    private readonly string _watched;

    public ConverterConfigurationResolverTests()
    {
        _app = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        _watched = Directory.CreateDirectory(Path.Combine(_root, "watched")).FullName;
        WriteGlobal("{\"extensions\":{\"puml\":{\"exe\":\"global-puml\",\"args\":\"%f\"},\"drawio\":{\"exe\":\"global-drawio\",\"args\":\"%f\"}}}");
    }

    [Fact]
    public void Nearest_local_file_is_inherited_by_descendants_and_siblings_use_their_own_chain()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(docs, "nested")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_watched, "other")).FullName;
        WriteLocal(docs, "{\"extensions\":{\"puml\":{\"exe\":\"docs-puml\",\"args\":\"%f\"}}}");
        var resolver = new ConverterConfigurationResolver(_app, _watched);

        Assert.True(resolver.TryResolveForFile(Path.Combine(nested, "diagram.puml"), out var inherited));
        Assert.Equal("docs-puml", inherited!.Converters["puml"].Executable);
        Assert.Equal("global-drawio", inherited.Converters["drawio"].Executable);
        Assert.True(resolver.TryResolveForFile(Path.Combine(other, "diagram.puml"), out var sibling));
        Assert.Equal("global-puml", sibling!.Converters["puml"].Executable);
    }

    [Fact]
    public void Child_local_file_replaces_inherited_local_layer_instead_of_merging_it()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(docs, "child")).FullName;
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"puml\":{\"exe\":\"docs-puml\",\"args\":\"%f\"},\"svg\":{\"exe\":\"docs-svg\",\"args\":\"%f\"}}}");
        WriteLocal(child, "{\"ignoreGlobals\":true,\"extensions\":{}}");
        var resolver = new ConverterConfigurationResolver(_app, _watched);

        Assert.True(resolver.TryResolveForFile(Path.Combine(child, "diagram.puml"), out var configuration));

        Assert.Empty(configuration!.Converters);
    }

    [Fact]
    public void Child_local_null_disables_global_but_does_not_drop_other_child_mappings()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        WriteLocal(docs, "{\"extensions\":{\"puml\":{\"exe\":\"docs-puml\",\"args\":\"%f\"},\"drawio\":null}}");
        var resolver = new ConverterConfigurationResolver(_app, _watched);

        Assert.True(resolver.TryResolveForFile(Path.Combine(docs, "diagram.puml"), out var configuration));

        Assert.Equal("docs-puml", configuration!.Converters["puml"].Executable);
        Assert.False(configuration.TryGetConverterForFile("diagram.drawio", out _));
    }

    [Fact]
    public void Root_ignore_globals_allows_missing_global_and_child_requiring_global_only_skips_its_branch()
    {
        File.Delete(Path.Combine(_app, "settings.json"));
        WriteLocal(_watched, "{\"ignoreGlobals\":true,\"extensions\":{\"puml\":{\"exe\":\"root-puml\",\"args\":\"%f\"}}}");
        var requiresGlobal = Directory.CreateDirectory(Path.Combine(_watched, "requires-global")).FullName;
        var childWithoutLocal = Directory.CreateDirectory(Path.Combine(requiresGlobal, "child")).FullName;
        WriteLocal(requiresGlobal, "{\"extensions\":{\"puml\":{\"exe\":\"child-puml\",\"args\":\"%f\"}}}");
        var allowed = Directory.CreateDirectory(Path.Combine(_watched, "allowed")).FullName;
        var diagnostics = new List<string>();
        var resolver = new ConverterConfigurationResolver(_app, _watched, diagnostics.Add);

        Assert.True(resolver.TryResolveForFile(Path.Combine(allowed, "a.puml"), out var inherited));
        Assert.Equal("root-puml", inherited!.Converters["puml"].Executable);
        Assert.False(resolver.TryResolveForFile(Path.Combine(requiresGlobal, "a.puml"), out _));
        Assert.False(resolver.TryResolveForFile(Path.Combine(childWithoutLocal, "a.puml"), out _));
        Assert.Single(diagnostics);
        Assert.Contains(requiresGlobal, diagnostics[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_child_local_skips_complete_branch_and_reports_path_reason_once()
    {
        var bad = Directory.CreateDirectory(Path.Combine(_watched, "bad")).FullName;
        var descendant = Directory.CreateDirectory(Path.Combine(bad, "descendant")).FullName;
        var good = Directory.CreateDirectory(Path.Combine(_watched, "good")).FullName;
        WriteLocal(bad, "not-json");
        var diagnostics = new List<string>();
        var resolver = new ConverterConfigurationResolver(_app, _watched, diagnostics.Add);

        Assert.False(resolver.TryResolveForFile(Path.Combine(bad, "a.puml"), out _));
        Assert.False(resolver.TryResolveForFile(Path.Combine(descendant, "a.puml"), out _));
        Assert.False(resolver.TryResolveForFile(Path.Combine(bad, "b.puml"), out _));
        Assert.True(resolver.TryResolveForFile(Path.Combine(good, "a.puml"), out var configuration));
        Assert.Equal("global-puml", configuration!.Converters["puml"].Executable);
        Assert.Single(diagnostics);
        Assert.Contains(Path.Combine(bad, ".gfwdog.json"), diagnostics[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Root_configuration_errors_prevent_startup()
    {
        WriteLocal(_watched, "{\"extensions\":{\"puml\":{\"exe\":\"bad\"}}}");
        var resolver = new ConverterConfigurationResolver(_app, _watched);

        var exception = Assert.Throws<ConfigurationLoadException>(() => resolver.ResolveRoot());

        Assert.Equal(Path.GetFullPath(Path.Combine(_watched, ".gfwdog.json")), exception.ConfigurationPath);
    }

    [Fact]
    public void Existing_directory_snapshot_is_not_reread_after_local_file_changes_or_is_deleted()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        var resolver = new ConverterConfigurationResolver(_app, _watched);
        Assert.True(resolver.TryResolveForFile(Path.Combine(docs, "a.puml"), out var first));
        Assert.Equal("global-puml", first!.Converters["puml"].Executable);

        WriteLocal(docs, "{\"extensions\":{\"puml\":{\"exe\":\"changed\",\"args\":\"%f\"}}}");
        Assert.True(resolver.TryResolveForFile(Path.Combine(docs, "a.puml"), out var second));
        Assert.Equal("global-puml", second!.Converters["puml"].Executable);
    }

    [Fact]
    public void Newly_discovered_directory_reads_local_file_once_and_inherits_under_new_parent()
    {
        var parent = Directory.CreateDirectory(Path.Combine(_watched, "parent")).FullName;
        var later = Directory.CreateDirectory(Path.Combine(parent, "later")).FullName;
        var resolver = new ConverterConfigurationResolver(_app, _watched);
        Assert.True(resolver.TryResolveForFile(Path.Combine(parent, "a.puml"), out var before));
        Assert.Equal("global-puml", before!.Converters["puml"].Executable);

        WriteLocal(parent, "{\"extensions\":{\"puml\":{\"exe\":\"parent-puml\",\"args\":\"%f\"}}}");
        Assert.True(resolver.TryResolveForFile(Path.Combine(later, "b.puml"), out var after));
        Assert.Equal("global-puml", after!.Converters["puml"].Executable);
        var fresh = new ConverterConfigurationResolver(_app, _watched);
        Assert.True(fresh.TryResolveForFile(Path.Combine(later, "b.puml"), out var reloaded));
        Assert.Equal("parent-puml", reloaded!.Converters["puml"].Executable);
    }

    [Fact]
    public async Task Notification_before_scan_uses_shared_snapshot_and_ignores_local_configuration_events()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"docs-x\",\"args\":\"%f\"}}}");
        var initial = WriteFile(Path.Combine(docs, "initial.x"));
        var later = WriteFile(Path.Combine(docs, "later.y"));
        var localFile = Path.Combine(docs, ".gfwdog.json");
        var registry = new FileObservationRegistry(new FixedClock(), new FixedMonotonicClock());
        var resolver = new ConverterConfigurationResolver(_app, _watched);
        await using var scans = new ScanRequestProducer((_, _) => Task.FromResult(new FileTreeScanResult([])), _watched);
        var notifications = new FileNotificationProcessor(_watched, resolver, registry, scans, new FixedClock(),
            attributes: _ => FileAttributes.Normal);

        notifications.Process(FileNotificationKind.Created, initial);
        notifications.Process(FileNotificationKind.Deleted, localFile);
        notifications.Process(FileNotificationKind.Created, localFile);
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"y\":{\"exe\":\"docs-y\",\"args\":\"%f\"}}}");
        notifications.Process(FileNotificationKind.Created, later);
        notifications.Process(FileNotificationKind.Created, Path.Combine(_watched, "root.puml"));
        var scan = new FileTreeScanner(_watched, resolver, registry);
        await scan.ScanAsync();

        Assert.Contains(Path.GetFullPath(initial), registry.States.Keys);
        Assert.Contains(Path.GetFullPath(Path.Combine(_watched, "root.puml")), registry.States.Keys);
        Assert.DoesNotContain(Path.GetFullPath(later), registry.States.Keys);
        Assert.DoesNotContain(Path.GetFullPath(localFile), registry.States.Keys);
    }

    [Fact]
    public async Task Worker_uses_the_configuration_selected_for_the_file_directory()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"child-tool\",\"args\":\"%n\"}}}");
        var file = WriteFile(Path.Combine(docs, "diagram.x"));
        var registry = new FileObservationRegistry(new FixedClock(), new FixedMonotonicClock());
        var resolver = new ConverterConfigurationResolver(_app, _watched);
        var runner = new CapturingRunner();
        var processor = new FileCommandProcessor(registry, new AlwaysExistingFileSystem(),
            new AvailableProbe(), runner, resolver, _watched, _app, new RecordingLog());
        registry.Register(Path.GetFullPath(file), DateTimeOffset.UtcNow);
        Assert.True(registry.TryDequeue(out var command));

        await processor.HandleAsync(command!, CancellationToken.None);

        Assert.Equal("child-tool", runner.Executable);
        Assert.Equal("diagram", runner.Arguments);
        Assert.Equal(Path.GetFullPath(_app), runner.WorkingDirectory);
    }

    [Fact]
    public async Task Recovery_keeps_observed_file_in_an_invalid_configuration_branch()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"%f\"}}}");
        var file = WriteFile(Path.Combine(docs, "known.x"));
        var registry = new FileObservationRegistry(new FixedClock(), new FixedMonotonicClock());
        var resolver = new ConverterConfigurationResolver(_app, _watched);
        var scanner = new FileTreeScanner(_watched, resolver, registry);
        await scanner.ScanAsync();
        Assert.Contains(Path.GetFullPath(file), registry.States.Keys);

        WriteLocal(docs, "not-json");
        await scanner.RecoverAsync();

        Assert.Contains(Path.GetFullPath(file), registry.States.Keys);
    }

    [Fact]
    public void Resolver_does_not_read_local_file_beyond_depth_limit()
    {
        var tooDeep = Path.Combine(_watched, Path.Combine(Enumerable.Repeat("d", 16).ToArray()), "file.puml");
        var resolver = new ConverterConfigurationResolver(_app, _watched);

        Assert.False(resolver.TryResolveForFile(tooDeep, out _));
    }

    [Fact]
    public void Selected_local_files_are_logged_once_including_root_before_runtime_log_is_attached()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(docs, "nested")).FullName;
        WriteLocal(_watched, "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"root\",\"args\":\"%f\"}}}");
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"x\":{\"exe\":\"docs\",\"args\":\"%f\"}}}");
        var resolver = new ConverterConfigurationResolver(_app, _watched);
        resolver.ResolveRoot();
        var messages = new List<string>();
        resolver.SetUsageLog(messages.Add);

        Assert.True(resolver.TryResolveForFile(Path.Combine(docs, "a.x"), out _));
        Assert.True(resolver.TryResolveForFile(Path.Combine(nested, "b.x"), out _));
        Assert.True(resolver.TryResolveForFile(Path.Combine(_watched, "root.x"), out _));

        Assert.Equal(2, messages.Count);
        Assert.Contains(messages, message => message == $"Using {Path.GetFullPath(Path.Combine(_watched, ".gfwdog.json"))}");
        Assert.Contains(messages, message => message == $"Using {Path.GetFullPath(Path.Combine(docs, ".gfwdog.json"))}");
    }

    [Fact]
    public void Global_file_is_loaded_once_per_resolver_activation()
    {
        Directory.CreateDirectory(Path.Combine(_watched, "sub"));
        var files = new CountingConfigurationFileSystem();
        var resolver = new ConverterConfigurationResolver(_app, _watched, null, files);

        Assert.True(resolver.TryResolveForFile(Path.Combine(_watched, "a.puml"), out _));
        Assert.True(resolver.TryResolveForFile(Path.Combine(_watched, "b.puml"), out _));
        Assert.True(resolver.TryResolveForFile(Path.Combine(_watched, "sub", "c.puml"), out _));

        Assert.Equal(1, files.GlobalReads);
    }

    [Fact]
    public async Task Scanner_uses_nearest_configuration_and_skips_invalid_branch_without_losing_siblings()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_watched, "docs")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(docs, "nested")).FullName;
        var bad = Directory.CreateDirectory(Path.Combine(_watched, "bad")).FullName;
        var good = Directory.CreateDirectory(Path.Combine(_watched, "good")).FullName;
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"puml\":{\"exe\":\"docs-puml\",\"args\":\"%f\"}}}");
        WriteLocal(bad, "not-json");
        var docFile = WriteFile(Path.Combine(docs, "docs.puml"));
        var nestedFile = WriteFile(Path.Combine(nested, "nested.puml"));
        var badFile = WriteFile(Path.Combine(bad, "bad.puml"));
        var goodFile = WriteFile(Path.Combine(good, "good.puml"));
        var notMapped = WriteFile(Path.Combine(docs, "ignored.drawio"));
        WriteLocal(docs, "{\"ignoreGlobals\":true,\"extensions\":{\"puml\":{\"exe\":\"docs-puml\",\"args\":\"%f\"}}}");
        var registry = new FileObservationRegistry(new FixedClock(), new FixedMonotonicClock());
        var diagnostics = new List<string>();
        var resolver = new ConverterConfigurationResolver(_app, _watched, diagnostics.Add);
        var scanner = new FileTreeScanner(_watched, resolver, registry, diagnostic: diagnostics.Add);

        var result = await scanner.ScanAsync();

        Assert.False(result.IsComplete);
        Assert.Contains(Path.GetFullPath(docFile), registry.States.Keys);
        Assert.Contains(Path.GetFullPath(nestedFile), registry.States.Keys);
        Assert.Contains(Path.GetFullPath(goodFile), registry.States.Keys);
        Assert.DoesNotContain(Path.GetFullPath(badFile), registry.States.Keys);
        Assert.DoesNotContain(Path.GetFullPath(notMapped), registry.States.Keys);
        Assert.DoesNotContain(registry.States.Keys, key => key.EndsWith(".gfwdog.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(diagnostics, diagnostic => diagnostic.Contains(bad, StringComparison.OrdinalIgnoreCase));
    }

    private void WriteGlobal(string json) => File.WriteAllText(Path.Combine(_app, "settings.json"), json);
    private static void WriteLocal(string directory, string json) => File.WriteAllText(Path.Combine(directory, ".gfwdog.json"), json);
    private static string WriteFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedClock : IClock { public DateTimeOffset Now => DateTimeOffset.UtcNow; }
    private sealed class FixedMonotonicClock : IMonotonicClock { public TimeSpan Elapsed => TimeSpan.Zero; }

    private sealed class CapturingRunner : IProcessRunner
    {
        public string? Executable { get; private set; }
        public string? Arguments { get; private set; }
        public string? WorkingDirectory { get; private set; }

        public Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory,
            CancellationToken cancellationToken, bool utf8Errors = false)
        {
            Executable = executable;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
            return Task.FromResult(new ProcessResult(0));
        }
    }

    private sealed class AlwaysExistingFileSystem : IFileSystem
    {
        public bool FileExists(string path) => true;
        public Stream OpenRead(string path) => Stream.Null;
    }

    private sealed class AvailableProbe : IExclusiveFileProbe
    {
        public ExclusiveProbeResult Probe(string path) => ExclusiveProbeResult.Available;
    }

    private sealed class RecordingLog : ILogSink
    {
        public void Write(string message) { }
    }

    private sealed class CountingConfigurationFileSystem : IConfigurationFileSystem
    {
        private readonly PhysicalConfigurationFileSystem _physical = PhysicalConfigurationFileSystem.Instance;
        public int GlobalReads { get; private set; }
        public bool FileExists(string path) => _physical.FileExists(path);
        public bool DirectoryExists(string path) => _physical.DirectoryExists(path);
        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(path);
        public byte[] ReadAllBytes(string path)
        {
            if (path.EndsWith("settings.json", StringComparison.OrdinalIgnoreCase)) GlobalReads++;
            return _physical.ReadAllBytes(path);
        }
    }
}
