using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class WindowsScriptCommandBuilderTests
{
    [Theory]
    [InlineData("convert.cmd", "input.puml", "cmd.exe", "/d /s /c \"\"convert.cmd\" input.puml\"")]
    [InlineData(@"C:\Tools\convert.cmd", "input.puml", "cmd.exe", "/d /s /c \"\"C:\\Tools\\convert.cmd\" input.puml\"")]
    [InlineData(@"C:\Tools With Space\转换.cmd", "\"C:\\Input Files\\圖 像.puml\" \"圖 像.svg\"", "cmd.exe", "/d /s /c \"\"C:\\Tools With Space\\转换.cmd\" \"C:\\Input Files\\圖 像.puml\" \"圖 像.svg\"\"")]
    public void Wraps_explicit_script_path_and_preserves_prepared_argument_string(
        string scriptPath, string arguments, string expectedExecutable, string expectedArguments)
    {
        var wrapped = WindowsScriptCommandBuilder.Prepare(new PreparedProcessCommand(scriptPath, arguments));

        Assert.Equal(expectedExecutable, wrapped.Executable);
        Assert.Equal(expectedArguments, wrapped.Arguments);
    }

    [Fact]
    public void Wraps_script_without_arguments_without_inventing_an_argument_separator()
    {
        var wrapped = WindowsScriptCommandBuilder.Prepare(new PreparedProcessCommand("tool.bat", string.Empty));

        Assert.Equal("cmd.exe", wrapped.Executable);
        Assert.Equal("/d /s /c \"\"tool.bat\"\"", wrapped.Arguments);
    }
}
