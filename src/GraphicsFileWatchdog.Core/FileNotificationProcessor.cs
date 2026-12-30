namespace GraphicsFileWatchdog.Core;

public enum FileNotificationKind { Created, Changed, Renamed, Deleted }

/// <summary>Classifies watcher notifications without performing directory traversal in the callback.</summary>
public sealed class FileNotificationProcessor
{
    private const int MaximumDirectoryDepth = 15;
    private readonly string _root;
    private readonly IConverterConfigurationProvider _configuration;
    private readonly FileObservationRegistry _registry;
    private readonly ScanRequestProducer _scans;
    private readonly IClock _clock;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, FileAttributes> _attributes;
    private readonly Func<string, DateTime> _lastWriteTimeUtc;

    public FileNotificationProcessor(string root, ConverterConfiguration configuration, FileObservationRegistry registry,
        ScanRequestProducer scans, IClock clock, Func<string, bool>? directoryExists = null,
        Func<string, DateTime>? lastWriteTimeUtc = null, Func<string, FileAttributes>? attributes = null)
        : this(root, new FixedConverterConfigurationProvider(configuration ?? throw new ArgumentNullException(nameof(configuration))),
            registry, scans, clock, directoryExists, lastWriteTimeUtc, attributes)
    {
    }

    public FileNotificationProcessor(string root, IConverterConfigurationProvider configuration, FileObservationRegistry registry,
        ScanRequestProducer scans, IClock clock, Func<string, bool>? directoryExists = null,
        Func<string, DateTime>? lastWriteTimeUtc = null, Func<string, FileAttributes>? attributes = null)
    {
        _root = Normalize(root);
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _scans = scans ?? throw new ArgumentNullException(nameof(scans));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _directoryExists = directoryExists ?? Directory.Exists;
        _attributes = attributes ?? File.GetAttributes;
        _lastWriteTimeUtc = lastWriteTimeUtc ?? File.GetLastWriteTimeUtc;
    }

    public void Process(FileNotificationKind kind, string path, string? oldPath = null)
    {
        var current = Normalize(path);
        if (kind == FileNotificationKind.Renamed)
        {
            if (oldPath is null) throw new ArgumentNullException(nameof(oldPath));
            var previous = Normalize(oldPath);
            if (IsWithinRoot(previous)) _registry.RemovePathOrSubtree(previous);
            if (IsWithinRoot(current)) ClassifyCurrent(current, discoverDirectory: true);
            return;
        }
        if (!IsWithinRoot(current)) return;
        switch (kind)
        {
            case FileNotificationKind.Created:
                ClassifyCurrent(current, discoverDirectory: true);
                break;
            case FileNotificationKind.Changed:
                ClassifyCurrent(current, discoverDirectory: false);
                break;
            case FileNotificationKind.Deleted:
                _registry.RemovePathOrSubtree(current);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private void ClassifyCurrent(string path, bool discoverDirectory)
    {
        if (IsDirectory(path))
        {
            if (discoverDirectory && GetDepth(path) <= MaximumDirectoryDepth)
                _scans.RequestSubtreeScan(path);
            return;
        }
        if (LocalConfigurationPath.IsConfigurationFile(path)) return;
        // A file's component count is one greater than its containing directory's depth.
        if (GetDepth(path) > MaximumDirectoryDepth + 1) return;
        if (!_configuration.TryResolveForFile(path, out var configuration) || configuration is null ||
            !configuration.TryGetConverterForFile(path, out _)) return;
        try
        {
            var attributes = _attributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                _registry.RemovePathOrSubtree(path);
                return;
            }
            var timestamp = _lastWriteTimeUtc(path);
            _registry.Register(path, new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)));
        }
        catch (FileNotFoundException) { _registry.RemovePathOrSubtree(path); }
        catch (DirectoryNotFoundException) { _registry.RemovePathOrSubtree(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Metadata is advisory; keeping a fresh observation lets the worker decide whether the file remains available.
            _registry.Register(path, _clock.Now);
        }
    }

    private bool IsDirectory(string path)
    {
        try { return _directoryExists(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private bool IsWithinRoot(string path)
    {
        var relative = Path.GetRelativePath(_root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison);
    }

    private int GetDepth(string path)
    {
        var relative = Path.GetRelativePath(_root, path);
        return relative == "." ? 0 : relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static string Normalize(string path) => Path.GetFullPath(path ?? throw new ArgumentNullException(nameof(path)));
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
