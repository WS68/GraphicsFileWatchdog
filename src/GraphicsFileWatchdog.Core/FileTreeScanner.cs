namespace GraphicsFileWatchdog.Core;

public enum ScanAreaStatus
{
    Completed,
    Inaccessible
}

public sealed record ScanAreaResult(string Path, ScanAreaStatus Status, string? Error = null);

public sealed record FileTreeScanResult(IReadOnlyList<ScanAreaResult> Areas)
{
    public bool IsComplete => Areas.All(area => area.Status == ScanAreaStatus.Completed);
}

public interface IFileTree
{
    IEnumerable<string> EnumerateFileSystemEntries(string directory);
    FileAttributes GetAttributes(string path);
    DateTime GetLastWriteTimeUtc(string path);
}

public sealed class PhysicalFileTree : IFileTree
{
    public IEnumerable<string> EnumerateFileSystemEntries(string directory) => Directory.EnumerateFileSystemEntries(directory);
    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
    public DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(path);
}

/// <summary>Background-capable directory scanner. It performs no dispatching or watcher work.</summary>
public sealed class FileTreeScanner
{
    private const int MaximumDirectoryDepth = 15;
    private readonly string _root;
    private readonly ConverterConfiguration _configuration;
    private readonly FileObservationRegistry _registry;
    private readonly IFileTree _fileTree;

    public FileTreeScanner(string root, ConverterConfiguration configuration, FileObservationRegistry registry, IFileTree? fileTree = null)
    {
        _root = Path.GetFullPath(root ?? throw new ArgumentNullException(nameof(root)));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _fileTree = fileTree ?? new PhysicalFileTree();
    }

    public Task<FileTreeScanResult> ScanAsync(string? subtree = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(subtree, cancellationToken), cancellationToken);

    public async Task<FileTreeScanResult> RecoverAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _registry.CaptureRevisions();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var result = await ScanAsync(null, cancellationToken, seen).ConfigureAwait(false);
        foreach (var pair in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Contains(pair.Key) || !IsConfirmedInaccessibleFree(pair.Key, result.Areas))
                continue;
            _registry.TryRemove(pair.Key, pair.Value);
        }
        return result;
    }

    private Task<FileTreeScanResult> ScanAsync(string? subtree, CancellationToken cancellationToken, HashSet<string> seen) =>
        Task.Run(() => Scan(subtree, cancellationToken, seen), cancellationToken);

    private FileTreeScanResult Scan(string? subtree, CancellationToken cancellationToken, HashSet<string>? seen = null)
    {
        var start = Path.GetFullPath(subtree ?? _root);
        if (!IsSameOrDescendant(start, _root))
            throw new ArgumentException("The scan path must be the watched root or a descendant.", nameof(subtree));

        var results = new List<ScanAreaResult>();
        var startDepth = GetDirectoryDepth(start);
        cancellationToken.ThrowIfCancellationRequested();
        if (startDepth > MaximumDirectoryDepth)
            return new FileTreeScanResult(results);

        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((start, startDepth));
        while (pending.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, depth) = pending.Pop();
            string[] entries;
            try
            {
                entries = _fileTree.EnumerateFileSystemEntries(directory).ToArray();
                results.Add(new ScanAreaResult(directory, ScanAreaStatus.Completed));
            }
            catch (Exception exception) when (IsLocalFileSystemFailure(exception))
            {
                results.Add(new ScanAreaResult(directory, ScanAreaStatus.Inaccessible, exception.Message));
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try
                {
                    attributes = _fileTree.GetAttributes(entry);
                }
                catch (Exception exception) when (IsLocalFileSystemFailure(exception))
                {
                    results.Add(new ScanAreaResult(entry, ScanAreaStatus.Inaccessible, exception.Message));
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (depth < MaximumDirectoryDepth && (attributes & FileAttributes.ReparsePoint) == 0)
                        pending.Push((entry, depth + 1));
                    continue;
                }

                if ((attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0 ||
                    !_configuration.TryGetConverterForFile(entry, out _))
                    continue;

                try
                {
                    var modified = _fileTree.GetLastWriteTimeUtc(entry);
                    var fullPath = Path.GetFullPath(entry);
                    seen?.Add(fullPath);
                    _registry.Register(fullPath, new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc)));
                }
                catch (Exception exception) when (IsLocalFileSystemFailure(exception))
                {
                    results.Add(new ScanAreaResult(entry, ScanAreaStatus.Inaccessible, exception.Message));
                }
            }
        }

        return new FileTreeScanResult(results);
    }

    private static bool IsConfirmedInaccessibleFree(string file, IReadOnlyList<ScanAreaResult> areas) =>
        areas.Any(area => area.Status == ScanAreaStatus.Completed && IsSameOrDescendant(file, area.Path)) &&
        !areas.Any(area => area.Status == ScanAreaStatus.Inaccessible && IsSameOrDescendant(file, area.Path));

    private static bool IsSameOrDescendant(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private int GetDirectoryDepth(string path)
    {
        var relative = Path.GetRelativePath(_root, path);
        if (relative == ".")
            return 0;
        return relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static bool IsLocalFileSystemFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;
}
