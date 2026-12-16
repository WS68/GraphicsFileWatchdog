using System.ComponentModel;

namespace GraphicsFileWatchdog.Core;

/// <summary>Performs an open-existing, read-only, exclusive probe and closes the handle before returning.</summary>
public sealed class ExclusiveFileProbe : IExclusiveFileProbe
{
    private readonly Action<string>? _beforeOpen;

    /// <summary>Creates a probe. The optional hook runs after argument validation and immediately before the OS open.</summary>
    public ExclusiveFileProbe(Action<string>? beforeOpen = null) => _beforeOpen = beforeOpen;

    public ExclusiveProbeResult Probe(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        try
        {
            _beforeOpen?.Invoke(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return ExclusiveProbeResult.Available;
        }
        catch (Exception exception) when (TryClassify(exception, out _))
        {
            TryClassify(exception, out var result);
            return result;
        }
    }

    private static bool TryClassify(Exception exception, out ExclusiveProbeResult result)
    {
        var error = exception switch
        {
            FileNotFoundException => 2,
            DirectoryNotFoundException => 3,
            UnauthorizedAccessException => 5,
            IOException => exception.HResult & 0xFFFF,
            Win32Exception win32 => win32.NativeErrorCode,
            _ => -1
        };

        result = error switch
        {
            2 or 3 => ExclusiveProbeResult.Missing,
            32 or 33 => ExclusiveProbeResult.SharingViolation,
            5 => ExclusiveProbeResult.AccessDenied,
            _ => ExclusiveProbeResult.OtherError
        };
        return exception is IOException or UnauthorizedAccessException or Win32Exception;
    }
}
