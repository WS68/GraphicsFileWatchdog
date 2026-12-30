namespace GraphicsFileWatchdog.Core;

internal interface IConfigurationFileSystem
{
    bool FileExists(string path);
    bool DirectoryExists(string path);
    FileAttributes GetAttributes(string path);
    byte[] ReadAllBytes(string path);
}

internal sealed class PhysicalConfigurationFileSystem : IConfigurationFileSystem
{
    public static PhysicalConfigurationFileSystem Instance { get; } = new();

    public bool FileExists(string path) => File.Exists(path);
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);
}

/// <summary>Selects the nearest local configuration layer without inheriting parent local layers.</summary>
public interface IConverterConfigurationProvider
{
    bool TryResolveForDirectory(string directoryPath, out ConverterConfiguration? configuration);
    bool TryResolveForFile(string filePath, out ConverterConfiguration? configuration);
    bool IsUnavailable(string directoryPath);
}

public sealed class FixedConverterConfigurationProvider : IConverterConfigurationProvider
{
    private readonly ConverterConfiguration _configuration;

    public FixedConverterConfigurationProvider(ConverterConfiguration configuration) =>
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

    public bool TryResolveForDirectory(string directoryPath, out ConverterConfiguration? configuration)
    {
        configuration = _configuration;
        return true;
    }

    public bool TryResolveForFile(string filePath, out ConverterConfiguration? configuration)
    {
        configuration = _configuration;
        return true;
    }

    public bool IsUnavailable(string directoryPath) => false;
}

/// <summary>Pure path helper for an exact configuration filename, including notification classification.</summary>
public static class LocalConfigurationPath
{
    public const string FileName = ".gfwdog.json";

    public static bool IsConfigurationFile(string path) =>
        string.Equals(Path.GetFileName(path), FileName,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

internal sealed record ConfigurationResolution(bool Success, ConverterConfiguration? Configuration,
    string? Diagnostic);

/// <summary>One thread-safe configuration resolver shared by discovery, notifications, and conversion.</summary>
public sealed class ConverterConfigurationResolver : IConverterConfigurationProvider
{
    private const int MaximumDirectoryDepth = 15;
    private readonly string _applicationDirectory;
    private readonly string _root;
    private Action<string>? _diagnostic;
    private Action<string>? _usageLog;
    private readonly IConfigurationFileSystem _fileSystem;
    private readonly object _gate = new();
    private readonly Dictionary<string, ResolvedDirectory> _resolutions = new(PathComparer);
    private readonly Dictionary<string, LocalSnapshot> _locals = new(PathComparer);
    private readonly List<string> _pendingUsage = new();
    private readonly HashSet<string> _loggedLocalFiles = new(PathComparer);
    private Tuple<ConverterConfiguration.ConfigurationLayer?, ConfigurationLoadException?>? _global;

    public ConverterConfigurationResolver(string applicationDirectory, string watchedRoot, Action<string>? diagnostic = null)
        : this(applicationDirectory, watchedRoot, diagnostic, null)
    {
    }

    internal ConverterConfigurationResolver(string applicationDirectory, string watchedRoot, Action<string>? diagnostic,
        IConfigurationFileSystem? fileSystem)
    {
        _applicationDirectory = NormalizeDirectory(applicationDirectory ?? throw new ArgumentNullException(nameof(applicationDirectory)));
        _root = NormalizeDirectory(watchedRoot ?? throw new ArgumentNullException(nameof(watchedRoot)));
        _diagnostic = diagnostic;
        _fileSystem = fileSystem ?? PhysicalConfigurationFileSystem.Instance;
    }

    public void SetDiagnostic(Action<string>? diagnostic) => _diagnostic = diagnostic;

    public void SetUsageLog(Action<string>? usageLog)
    {
        List<string>? pending = null;
        lock (_gate)
        {
            _usageLog = usageLog;
            if (usageLog is not null && _pendingUsage.Count != 0)
            {
                pending = new List<string>(_pendingUsage);
                _pendingUsage.Clear();
            }
        }
        if (pending is not null)
        {
            foreach (var message in pending) usageLog!(message);
        }
    }

    public ConverterConfiguration ResolveRoot()
    {
        ResolvedDirectory resolution;
        lock (_gate)
        {
            resolution = ResolveDirectoryLocked(_root);
        }
        FlushUsage();
        if (resolution.Error is not null)
            throw resolution.Error;
        return resolution.Configuration!;
    }

    internal ConfigurationResolution ResolveForDirectory(string directoryPath)
    {
        if (!TryNormalizeDirectory(directoryPath, out var directory) ||
            !IsSameOrDescendant(directory, _root) || GetDirectoryDepth(directory) > MaximumDirectoryDepth)
            return new ConfigurationResolution(false, null, null);

        ConfigurationResolution cachedResolution;
        lock (_gate)
        {
            if (_resolutions.TryGetValue(directory, out var known))
                cachedResolution = Report(known);
            else
                cachedResolution = default!;
        }
        if (cachedResolution is not null)
        {
            FlushUsage();
            return cachedResolution;
        }

        // A path that does not yet exist is not a discovered directory; do not freeze a snapshot for it.
        if (!IsOrdinaryDirectoryPath(directory))
            return new ConfigurationResolution(false, null, null);

        ConfigurationResolution resolution;
        lock (_gate)
        {
            if (_resolutions.TryGetValue(directory, out var known))
                resolution = Report(known);
            else
                resolution = Report(ResolveDirectoryLocked(directory));
        }
        FlushUsage();
        return resolution;
    }

    private ConfigurationResolution Report(ResolvedDirectory resolution)
    {
        if (resolution.Error is null)
            return new ConfigurationResolution(true, resolution.Configuration, null);
        string? diagnostic = null;
        if (!resolution.Reported && resolution.Diagnostic is not null)
        {
            resolution.Reported = true;
            diagnostic = resolution.Diagnostic;
        }
        return new ConfigurationResolution(false, null, diagnostic);
    }

    public bool TryResolveForDirectory(string directoryPath, out ConverterConfiguration? configuration)
    {
        var resolution = ResolveForDirectory(directoryPath);
        if (resolution.Diagnostic is not null) _diagnostic?.Invoke(resolution.Diagnostic);
        FlushUsage();
        configuration = resolution.Success ? resolution.Configuration : null;
        return configuration is not null;
    }

    internal ConfigurationResolution ResolveForFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return new ConfigurationResolution(false, null, null);
        string fullPath;
        string? directory;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(filePath));
            directory = Path.GetDirectoryName(fullPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return new ConfigurationResolution(false, null, null);
        }
        if (directory is null || LocalConfigurationPath.IsConfigurationFile(fullPath) ||
            !IsSameOrDescendant(fullPath, _root) || GetFileDepth(fullPath) > MaximumDirectoryDepth + 1)
            return new ConfigurationResolution(false, null, null);
        return ResolveForDirectory(directory);
    }

    public bool TryResolveForFile(string filePath, out ConverterConfiguration? configuration)
    {
        var resolution = ResolveForFile(filePath);
        if (resolution.Diagnostic is not null) _diagnostic?.Invoke(resolution.Diagnostic);
        FlushUsage();
        configuration = resolution.Success ? resolution.Configuration : null;
        return configuration is not null;
    }

    public bool IsUnavailable(string directoryPath)
    {
        var resolution = ResolveForDirectory(directoryPath);
        if (resolution.Diagnostic is not null) _diagnostic?.Invoke(resolution.Diagnostic);
        FlushUsage();
        return !resolution.Success;
    }

    private ResolvedDirectory ResolveDirectoryLocked(string directory)
    {
        if (_resolutions.TryGetValue(directory, out var cached))
            return cached;

        ResolvedDirectory? parentResolution = null;
        if (!string.Equals(directory, _root, PathComparison))
        {
            var parent = GetParentDirectory(directory);
            if (parent is null || !IsSameOrDescendant(parent, _root))
                return ResolvedDirectory.Failed(new ConfigurationLoadException(directory, "the watched root boundary is invalid"), null);
            parentResolution = ResolveDirectoryLocked(parent);
            if (parentResolution.Error is not null)
            {
                // Share the owner's failure so the branch is reported once, whichever member is resolved first.
                _resolutions[directory] = parentResolution;
                return parentResolution;
            }
        }

        var local = GetLocalSnapshotLocked(directory);
        ResolvedDirectory resolution;
        if (local.Error is not null)
        {
            resolution = ResolvedDirectory.Failed(local.Error,
                $"Skipping configuration branch '{directory}': {local.Error.Message}");
        }
        else if (local.Layer is not null)
        {
            RecordLocalFileUsageLocked(Path.Combine(directory, LocalConfigurationPath.FileName));
            if (local.Layer.IgnoreGlobals)
            {
                resolution = ResolvedDirectory.Success(ConverterConfiguration.Create(local.Layer));
            }
            else
            {
                var global = GetGlobalLocked();
                resolution = global.Item2 is null
                    ? ResolvedDirectory.Success(ConverterConfiguration.Merge(global.Item1!, local.Layer))
                    : ResolvedDirectory.Failed(global.Item2, GlobalRequiredDiagnostic(directory, global.Item2));
            }
        }
        else if (string.Equals(directory, _root, PathComparison))
        {
            var global = GetGlobalLocked();
            resolution = global.Item2 is null
                ? ResolvedDirectory.Success(ConverterConfiguration.Create(global.Item1!))
                : ResolvedDirectory.Failed(global.Item2, global.Item2.Message);
        }
        else
        {
            resolution = parentResolution!;
        }

        _resolutions[directory] = resolution;
        return resolution;
    }

    private string GlobalRequiredDiagnostic(string directory, ConfigurationLoadException error) =>
        $"Skipping configuration branch '{directory}': local configuration requires global settings: {error.Message}";

    private void RecordLocalFileUsageLocked(string localPath)
    {
        var fullPath = Path.GetFullPath(localPath);
        if (_loggedLocalFiles.Add(fullPath))
            _pendingUsage.Add($"using {fullPath}");
    }

    private void FlushUsage()
    {
        Action<string>? usageLog;
        List<string>? pending = null;
        lock (_gate)
        {
            usageLog = _usageLog;
            if (usageLog is null || _pendingUsage.Count == 0) return;
            pending = new List<string>(_pendingUsage);
            _pendingUsage.Clear();
        }
        foreach (var message in pending) usageLog(message);
    }

    private LocalSnapshot GetLocalSnapshotLocked(string directory)
    {
        var localPath = Path.Combine(directory, LocalConfigurationPath.FileName);
        if (_locals.TryGetValue(directory, out var cached))
            return cached;

        LocalSnapshot snapshot;
        if (!_fileSystem.FileExists(localPath) && !_fileSystem.DirectoryExists(localPath))
        {
            snapshot = LocalSnapshot.None;
        }
        else
        {
            try
            {
                var attributes = _fileSystem.GetAttributes(localPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ConfigurationLoadException(Path.GetFullPath(localPath), "local configuration cannot be a reparse point");
                var layer = ConverterConfiguration.LoadLayer(localPath, allowEmpty: true, allowIgnoreGlobals: true, _fileSystem);
                snapshot = new LocalSnapshot(layer, null);
            }
            catch (ConfigurationLoadException exception)
            {
                snapshot = new LocalSnapshot(null, exception);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
            {
                snapshot = new LocalSnapshot(null, new ConfigurationLoadException(Path.GetFullPath(localPath), exception.Message, exception));
            }
        }
        _locals[directory] = snapshot;
        return snapshot;
    }

    private Tuple<ConverterConfiguration.ConfigurationLayer?, ConfigurationLoadException?> GetGlobalLocked()
    {
        if (_global is not null) return _global;
        try
        {
            var globalPath = Path.Combine(_applicationDirectory, "settings.json");
            var layer = ConverterConfiguration.LoadLayer(globalPath, allowEmpty: false, allowIgnoreGlobals: false, _fileSystem);
            _global = Tuple.Create<ConverterConfiguration.ConfigurationLayer?, ConfigurationLoadException?>(layer, null);
        }
        catch (ConfigurationLoadException exception)
        {
            _global = Tuple.Create<ConverterConfiguration.ConfigurationLayer?, ConfigurationLoadException?>(null, exception);
        }
        return _global;
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool TryNormalizeDirectory(string path, out string directory)
    {
        directory = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            directory = NormalizeDirectory(path);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private int GetDirectoryDepth(string directory)
    {
        var relative = Path.GetRelativePath(_root, directory);
        return relative == "." ? 0 : relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private int GetFileDepth(string file)
    {
        var relative = Path.GetRelativePath(_root, file);
        return relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static string? GetParentDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        return parent is null ? null : Path.TrimEndingDirectorySeparator(parent);
    }

    private bool IsOrdinaryDirectoryPath(string directory)
    {
        var current = directory;
        while (true)
        {
            var attributes = GetAttributesOrNull(current);
            if (attributes is null || (attributes.Value & FileAttributes.Directory) == 0)
                return false;
            if (string.Equals(current, _root, PathComparison))
                return true;
            if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
                return false;
            var parent = GetParentDirectory(current);
            if (parent is null || !IsSameOrDescendant(parent, _root))
                return false;
            current = parent;
        }
    }

    private FileAttributes? GetAttributesOrNull(string path)
    {
        try
        {
            return _fileSystem.GetAttributes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsSameOrDescendant(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison);
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed class ResolvedDirectory
    {
        private ResolvedDirectory(ConverterConfiguration? configuration, ConfigurationLoadException? error, string? diagnostic)
        {
            Configuration = configuration;
            Error = error;
            Diagnostic = diagnostic;
        }

        public ConverterConfiguration? Configuration { get; }
        public ConfigurationLoadException? Error { get; }
        public string? Diagnostic { get; }
        public bool Reported { get; set; }

        public static ResolvedDirectory Success(ConverterConfiguration configuration) => new(configuration, null, null);
        public static ResolvedDirectory Failed(ConfigurationLoadException error, string? diagnostic) => new(null, error, diagnostic);
    }

    private sealed record LocalSnapshot(ConverterConfiguration.ConfigurationLayer? Layer, ConfigurationLoadException? Error)
    {
        public static LocalSnapshot None { get; } = new(null, null);
    }
}
