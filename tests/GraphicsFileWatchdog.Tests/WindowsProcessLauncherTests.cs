using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class WindowsProcessLauncherTests
{
    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_decodes_selected_error_encoding(bool utf8)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = utf8 ? Encoding.UTF8 : Encoding.GetEncoding((int)GetACP());
        var expected = encoding.GetString(encoding.GetBytes("Ошибка: тест\nsecond 世界\n"));
        var runner = new WindowsProcessRunner(new WindowsProcessLauncher());
        var result = await runner.RunAsync(Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"),
            $"--error-text {encoding.CodePage} 7", AppContext.BaseDirectory, CancellationToken.None, utf8);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(expected, result.StandardError);
        Assert.False(result.ErrorTruncated);
    }

    [Fact]
    public async Task Runner_does_not_split_surrogate_pair_at_capture_limit()
    {
        var runner = new WindowsProcessRunner(new WindowsProcessLauncher());
        var result = await runner.RunAsync(Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"),
            "--error-boundary", AppContext.BaseDirectory, CancellationToken.None, true);
        Assert.True(result.ErrorTruncated);
        Assert.Equal(new string('a', WindowsProcessRunner.MaximumErrorCharacters - 1), result.StandardError);
    }

    [Fact]
    public async Task Launches_stub_with_prepared_argument_string_and_application_working_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-process-{Guid.NewGuid():N}");
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(root, "application directory")).FullName;
        try
        {
            var stubPath = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
            var arguments = "\"\" \"Unicode 世界 with spaces\" plain";
            var launcher = new WindowsProcessLauncher();
            using var session = await launcher.LaunchAsync(stubPath, arguments, applicationDirectory, CancellationToken.None);

            Assert.NotNull(session.Process);
            await session.Process.WaitForExitAsync();
            Assert.Equal(0, session.Process.ExitCode);

            var captured = JsonSerializer.Deserialize<CapturedInvocation>(
                await File.ReadAllTextAsync(Path.Combine(applicationDirectory, "captured.json")));
            Assert.NotNull(captured);
            Assert.Equal(applicationDirectory, captured!.WorkingDirectory);
            Assert.Equal(["", "Unicode 世界 with spaces", "plain"], captured.Arguments);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task Real_process_observes_whole_file_tokens_application_directory_exit_and_drained_streams(int exitCode)
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-win-int {Guid.NewGuid():N}");
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(root, "application 世界")).FullName;
        var inputPath = Path.GetFullPath(Path.Combine(root, "input diagram 世界.puml"));
        var outputPath = Path.Combine(root, "input diagram 世界.svg");
        try
        {
            var stubPath = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
            var arguments = $"\"{inputPath}\" \"{outputPath}\" --record-invocation {exitCode}";
            var runner = new WindowsProcessRunner(new WindowsProcessLauncher());

            Assert.Equal(exitCode, (await runner.RunAsync(stubPath, arguments, applicationDirectory, CancellationToken.None)).ExitCode);

            var captured = JsonSerializer.Deserialize<CapturedInvocation>(await File.ReadAllTextAsync(
                Path.Combine(applicationDirectory, "captured.json")));
            Assert.NotNull(captured);
            Assert.Equal(applicationDirectory, captured!.WorkingDirectory);
            Assert.Equal([inputPath, outputPath, "--record-invocation", exitCode.ToString()], captured.Arguments);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Launch_failure_reports_stage_and_executable_without_exit_code()
    {
        var missingExecutable = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.exe");
        var exception = await Assert.ThrowsAsync<ProcessLaunchException>(() =>
            new WindowsProcessLauncher().LaunchAsync(missingExecutable, "", Path.GetTempPath(), CancellationToken.None));

        Assert.Equal(missingExecutable, exception.Executable);
        Assert.Equal("Process.Start", exception.Stage);
        Assert.Contains(missingExecutable, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("exit code", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Same_explicit_program_path_is_retried_after_program_appears()
    {
        Assert.True(OperatingSystem.IsWindows());
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-program-appears-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var program = Path.Combine(root, "converter.exe");
        var sourceDirectory = AppContext.BaseDirectory;
        try
        {
            foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                File.Copy(Path.Combine(sourceDirectory, "ProcessStub" + suffix), Path.Combine(root, "ProcessStub" + suffix));

            var launcher = new WindowsProcessLauncher();
            var firstAttempt = await Assert.ThrowsAsync<ProcessLaunchException>(() =>
                launcher.LaunchAsync(program, "", root, CancellationToken.None));
            Assert.Equal(program, firstAttempt.Executable);

            File.Copy(Path.Combine(sourceDirectory, "ProcessStub.exe"), program);
            using var session = await launcher.LaunchAsync(program, "", root, CancellationToken.None);
            await session.Process.WaitForExitAsync();
            Assert.Equal(0, session.Process.ExitCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task Runner_drains_both_streams_and_returns_foreground_exit_code(int exitCode)
    {
        var launcher = new WindowsProcessLauncher();
        var runner = new WindowsProcessRunner(launcher);
        var result = await runner.RunAsync(Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"),
            $"--streams {exitCode}", AppContext.BaseDirectory, CancellationToken.None);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(WindowsProcessRunner.MaximumErrorCharacters, result.StandardError.Length);
        Assert.True(result.ErrorTruncated);
    }

    [Fact]
    public async Task Runner_cancellation_terminates_foreground_process_tree_and_observes_exit()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gfwdog-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var childPidPath = Path.Combine(root, "child.pid");
        using var cancellation = new CancellationTokenSource();
        try
        {
            var runner = new WindowsProcessRunner(new WindowsProcessLauncher());
            var run = runner.RunAsync(Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe"),
                $"--parent \"{childPidPath}\"", root, cancellation.Token);

            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                while (!File.Exists(childPidPath))
                    await Task.Delay(20, deadline.Token);
            }

            var childPid = int.Parse(await File.ReadAllTextAsync(childPidPath));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.False(IsProcessAlive(childPid));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Runner_reports_process_tree_termination_failure_without_returning_exit_code()
    {
        using var cancellation = new CancellationTokenSource();
        var executable = Path.Combine(AppContext.BaseDirectory, "ProcessStub.exe");
        var process = Process.Start(new ProcessStartInfo(executable, "--child unused")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        })!;
        try
        {
            var runner = new WindowsProcessRunner(new FixedSessionLauncher(new FailingStopSession(process)));
            var run = runner.RunAsync(executable, "", AppContext.BaseDirectory, cancellation.Token);
            cancellation.Cancel();

            var exception = await Assert.ThrowsAsync<ProcessTerminationException>(() => run);
            Assert.Contains("simulated stop failure", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class FixedSessionLauncher(IProcessSession session) : IProcessLauncher
    {
        public Task<IProcessSession> LaunchAsync(string executable, string arguments, string workingDirectory,
            CancellationToken cancellationToken, bool utf8Errors = false) => Task.FromResult(session);
    }

    private sealed class FailingStopSession(Process process) : IProcessSession
    {
        public Process Process { get; } = process;
        public Task StopAsync() => Task.FromException(new InvalidOperationException("simulated stop failure"));
        public void Dispose() { }
    }

    private sealed record CapturedInvocation(string WorkingDirectory, string[] Arguments);
}
