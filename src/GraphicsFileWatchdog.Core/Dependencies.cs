using System.Diagnostics;
using System.Text;

namespace GraphicsFileWatchdog.Core;

public interface IClock
{
    DateTimeOffset Now { get; }
}

public interface IFileSystem
{
    bool FileExists(string path);
    Stream OpenRead(string path);
}

public enum ExclusiveProbeResult
{
    Available,
    Missing,
    SharingViolation,
    AccessDenied,
    OtherError
}

public interface IExclusiveFileProbe
{
    ExclusiveProbeResult Probe(string path);
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false);
}

public sealed record ProcessResult(int ExitCode, string StandardError = "", bool ErrorTruncated = false);

public sealed class WindowsProcessRunner(IProcessLauncher launcher) : IProcessRunner
{
    public const int MaximumErrorCharacters = 65_536;
    private readonly IProcessLauncher _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));

    public async Task<ProcessResult> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false)
    {
        using var session = await _launcher.LaunchAsync(executable, arguments, workingDirectory, cancellationToken, utf8Errors).ConfigureAwait(false);
        var process = session.Process;
        var stdout = DrainAsync(process.StandardOutput);
        var stderr = CaptureErrorAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                await session.StopAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                throw new ProcessTerminationException(exception);
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        var (text, truncated) = await stderr.ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, text, truncated);
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) != 0) { }
    }

    private static async Task<(string Text, bool Truncated)> CaptureErrorAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        var captured = new StringBuilder();
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        {
            var take = Math.Min(count, MaximumErrorCharacters - captured.Length);
            captured.Append(buffer, 0, take);
            if (take != count) truncated = true;
        }
        if (truncated && captured.Length > 0 && char.IsHighSurrogate(captured[^1]))
            captured.Length--;
        return (captured.ToString(), truncated);
    }
}

public interface IProcessLauncher
{
    Task<IProcessSession> LaunchAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken, bool utf8Errors = false);
}

public interface IProcessSession : IDisposable
{
    Process Process { get; }
    Task StopAsync();
}

public interface ILogSink
{
    void Write(string message);
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.Now;
}

public sealed class PhysicalFileSystem : IFileSystem
{
    public bool FileExists(string path) => File.Exists(path);

    public Stream OpenRead(string path) => File.OpenRead(path);
}

public sealed class TimestampedLog : ILogSink
{
    public const int MaximumLines = 1_000;
    private readonly IClock _clock;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();

    public TimestampedLog(IClock clock) => _clock = clock;

    public event Action<string>? Changed;

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
            {
                return _lines.ToArray();
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
        }
    }

    public void Write(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string[] lines;
        lock (_gate)
        {
            var timestamp = $"[{_clock.Now:HH:mm:ss}] ";
            var normalized = message.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            lines = normalized.Split('\n').Select(part => timestamp + part).ToArray();
            foreach (var line in lines)
            {
                _lines.Enqueue(line);
                if (_lines.Count > MaximumLines)
                {
                    _lines.Dequeue();
                }
            }
        }

        foreach (var line in lines)
        {
            Changed?.Invoke(line);
        }
    }
}
