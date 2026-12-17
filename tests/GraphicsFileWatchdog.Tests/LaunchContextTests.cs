using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class LaunchContextTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "GraphicsFileWatchdog tests " + Guid.NewGuid().ToString("N"));

    public LaunchContextTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("-i", false)]
    [InlineData("--initial-message", false)]
    [InlineData("-i", true)]
    [InlineData("--initial-message", true)]
    public void Initial_message_option_accepts_both_positions(string flag, bool afterPath)
    {
        var args = afterPath ? new[] { ".", flag } : new[] { flag, "." };
        Assert.True(LaunchContext.TryCreate(args, _root, _root, out var context, out _));
        Assert.True(context!.InitialMessage);
        Assert.Equal(Path.GetFullPath(_root), context.WatchedRoot);
        Assert.True(LaunchContext.TryCreate([flag], _root, _root, out context, out _));
        Assert.True(context!.InitialMessage);
        Assert.False(LaunchContext.TryCreate([flag, ".", "."], _root, _root, out _, out var error));
        Assert.Equal(StartupDiagnosticCode.TooManyArguments, error!.Code);
    }

    [Fact]
    public void Captures_independent_directories_and_resolves_relative_root_from_launch()
    {
        var launch = Directory.CreateDirectory(Path.Combine(_root, "launch")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(_root, "application")).FullName;
        var watched = Directory.CreateDirectory(Path.Combine(launch, "watched with spaces")).FullName;
        var originalWorkingDirectory = Environment.CurrentDirectory;

        var success = LaunchContext.TryCreate(["watched with spaces"], launch, app, out var context, out var error);

        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(Path.GetFullPath(launch), context!.LaunchDirectory);
        Assert.Equal(Path.GetFullPath(app), context.ApplicationDirectory);
        Assert.Equal(Path.GetFullPath(watched), context.WatchedRoot);
        Assert.Equal(originalWorkingDirectory, Environment.CurrentDirectory);
    }

    [Fact]
    public void No_argument_watches_launch_directory()
    {
        var launch = Directory.CreateDirectory(Path.Combine(_root, "launch")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(_root, "application")).FullName;

        Assert.True(LaunchContext.TryCreate([], launch, app, out var context, out var error));
        Assert.Null(error);
        Assert.Equal(Path.GetFullPath(launch), context!.WatchedRoot);
    }

    [Fact]
    public void Accepts_absolute_root_containing_spaces_without_changing_working_directory()
    {
        var launch = Directory.CreateDirectory(Path.Combine(_root, "launch")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(_root, "application")).FullName;
        var watched = Directory.CreateDirectory(Path.Combine(_root, "absolute watched root")).FullName;
        var originalWorkingDirectory = Environment.CurrentDirectory;

        var success = LaunchContext.TryCreate([watched], launch, app, out var context, out var error);

        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(Path.GetFullPath(watched), context!.WatchedRoot);
        Assert.Equal(originalWorkingDirectory, Environment.CurrentDirectory);
    }

    [Fact]
    public void Rejects_extra_arguments_with_structured_diagnostic()
    {
        var success = LaunchContext.TryCreate(["one", "two"], _root, _root, out var context, out var error);

        Assert.False(success);
        Assert.Null(context);
        Assert.Equal(StartupDiagnosticCode.TooManyArguments, error!.Code);
        Assert.NotEmpty(error.Message);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("")]
    public void Rejects_missing_or_inaccessible_root(string argument)
    {
        var success = LaunchContext.TryCreate([argument], _root, _root, out var context, out var error);

        Assert.False(success);
        Assert.Null(context);
        Assert.Equal(StartupDiagnosticCode.InvalidWatchedRoot, error!.Code);
    }

    [Fact]
    public void Rejects_existing_but_inaccessible_root_before_startup_can_receive_context()
    {
        var existingRoot = Directory.CreateDirectory(Path.Combine(_root, "existing but inaccessible")).FullName;
        var probeCalled = false;

        var success = LaunchContext.TryCreate(
            [existingRoot], _root, _root,
            path =>
            {
                probeCalled = true;
                Assert.Equal(existingRoot, path);
                throw new UnauthorizedAccessException("simulated denied directory enumeration");
            },
            out var context, out var error);

        Assert.True(Directory.Exists(existingRoot));
        Assert.True(probeCalled);
        Assert.False(success);
        Assert.Null(context);
        Assert.Equal(StartupDiagnosticCode.InvalidWatchedRoot, error!.Code);
        Assert.Equal(existingRoot, error.Path);
        Assert.Contains("inaccessible", error.Message);
    }

    [Fact]
    public void Rejects_missing_application_directory_with_structured_diagnostic()
    {
        var launch = Directory.CreateDirectory(Path.Combine(_root, "launch")).FullName;
        var missingApplication = Path.Combine(_root, "missing application");

        var success = LaunchContext.TryCreate([], launch, missingApplication, out var context, out var error);

        Assert.False(success);
        Assert.Null(context);
        Assert.Equal(StartupDiagnosticCode.InvalidApplicationDirectory, error!.Code);
        Assert.Equal(missingApplication, error.Path);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
