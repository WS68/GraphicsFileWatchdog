using System.Diagnostics;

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
    Task<int> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken);
}

public sealed class WindowsProcessRunner(IProcessLauncher launcher) : IProcessRunner
{
    private readonly IProcessLauncher _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));

    public async Task<int> RunAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        using var session = await _launcher.LaunchAsync(executable, arguments, workingDirectory, cancellationToken).ConfigureAwait(false);
        var process = session.Process;
        var stdout = DrainAsync(process.StandardOutput);
        var stderr = DrainAsync(process.StandardError);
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
        return process.ExitCode;
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) != 0) { }
    }
}

public interface IProcessLauncher
{
    Task<IProcessSession> LaunchAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken);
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
