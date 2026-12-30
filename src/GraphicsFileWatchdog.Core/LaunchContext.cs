namespace GraphicsFileWatchdog.Core;

public enum StartupDiagnosticCode
{
    TooManyArguments,
    UnsupportedOption,
    InvalidLaunchDirectory,
    InvalidApplicationDirectory,
    InvalidWatchedRoot,
    InvalidConfiguration
}

public sealed record StartupDiagnostic(StartupDiagnosticCode Code, string Message, string? Path = null);

public sealed record LaunchContext(string LaunchDirectory, string ApplicationDirectory, string WatchedRoot)
{
    public static bool TryCreate(
        string[] arguments,
        string launchDirectory,
        string applicationDirectory,
        out LaunchContext? context,
        out StartupDiagnostic? diagnostic) =>
        TryCreate(arguments, launchDirectory, applicationDirectory, ProbeDirectoryAccess, out context, out diagnostic);

    // Injectable access probe makes permission failures testable without modifying ACLs.
    internal static bool TryCreate(
        string[] arguments,
        string launchDirectory,
        string applicationDirectory,
        Action<string> accessProbe,
        out LaunchContext? context,
        out StartupDiagnostic? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(accessProbe);
        context = null;
        diagnostic = null;

        var removedOption = arguments.FirstOrDefault(argument => argument is "-i" or "--initial-message");
        if (removedOption is not null)
        {
            diagnostic = new(StartupDiagnosticCode.UnsupportedOption,
                $"The '{removedOption}' option has been removed; the 'All files processed.' notification is always enabled. Run with zero or one directory argument.",
                removedOption);
            return false;
        }

        if (arguments.Length > 1)
        {
            diagnostic = new(StartupDiagnosticCode.TooManyArguments, "Expected zero or one watched-root argument.");
            return false;
        }

        if (arguments.Length == 1 && string.IsNullOrWhiteSpace(arguments[0]))
        {
            diagnostic = new(StartupDiagnosticCode.InvalidWatchedRoot, "The watched-root argument cannot be empty.", arguments[0]);
            return false;
        }

        if (!TryNormalizeDirectory(launchDirectory, out var launch))
        {
            diagnostic = new(StartupDiagnosticCode.InvalidLaunchDirectory, "The launch directory is invalid.", launchDirectory);
            return false;
        }

        if (!TryNormalizeDirectory(applicationDirectory, out var application))
        {
            diagnostic = new(StartupDiagnosticCode.InvalidApplicationDirectory, "The application directory is invalid.", applicationDirectory);
            return false;
        }

        string root;
        try
        {
            root = Path.GetFullPath(arguments.Length == 0 ? launch : arguments[0], launch);
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException("The watched root does not exist or is not a directory.");

            accessProbe(root);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            diagnostic = new(StartupDiagnosticCode.InvalidWatchedRoot, $"The watched root is invalid or inaccessible: {exception.Message}", arguments.Length == 0 ? launch : arguments[0]);
            return false;
        }

        context = new(launch, application, Path.TrimEndingDirectorySeparator(root));
        diagnostic = null;
        return true;
    }

    private static void ProbeDirectoryAccess(string root)
    {
        // Opening an enumerator forces an access check without changing process-wide state.
        using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
        _ = entries.MoveNext();
    }

    private static bool TryNormalizeDirectory(string path, out string normalized)
    {
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Directory.Exists(normalized);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            normalized = string.Empty;
            return false;
        }
    }
}
