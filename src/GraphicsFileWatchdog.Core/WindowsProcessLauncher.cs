using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GraphicsFileWatchdog.Core;

public sealed class WindowsProcessLauncher : IProcessLauncher
{
    public Task<IProcessSession> LaunchAsync(string executable, string arguments, string workingDirectory,
        CancellationToken cancellationToken, bool utf8Errors = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = GetErrorEncoding(utf8Errors),
            CreateNoWindow = true
        };

        try
        {
            var process = Process.Start(startInfo);
            if (process is null)
                throw new ProcessLaunchException(executable, "Process.Start returned no process.");

            return Task.FromResult<IProcessSession>(new WindowsProcessSession(process));
        }
        catch (ProcessLaunchException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ProcessLaunchException(executable, exception.Message, exception);
        }
    }

    private static Encoding GetErrorEncoding(bool utf8Errors)
    {
        if (utf8Errors) return Encoding.UTF8;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return OperatingSystem.IsWindows() ? Encoding.GetEncoding((int)GetACP()) : Encoding.UTF8;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();
}

public sealed class WindowsProcessSession(Process process) : IProcessSession
{
    public Process Process { get; } = process ?? throw new ArgumentNullException(nameof(process));

    public async Task StopAsync()
    {
        if (!Process.HasExited)
            Process.Kill(entireProcessTree: true);

        await Process.WaitForExitAsync().ConfigureAwait(false);
    }

    public void Dispose() => Process.Dispose();
}

public sealed class ProcessTerminationException(Exception innerException)
    : Exception($"Failed to terminate the converter process tree: {innerException.Message}", innerException);

public sealed class ProcessLaunchException : Exception
{
    public ProcessLaunchException(string executable, string message, Exception? innerException = null)
        : base($"Process launch failed for '{executable}' (stage: Process.Start): {message}", innerException)
    {
        Executable = executable;
        Stage = "Process.Start";
    }

    public string Executable { get; }
    public string Stage { get; }
}
