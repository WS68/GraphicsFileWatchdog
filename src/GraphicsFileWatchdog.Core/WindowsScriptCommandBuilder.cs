namespace GraphicsFileWatchdog.Core;

/// <summary>Builds the minimal cmd.exe invocation for an explicitly configured script.</summary>
public static class WindowsScriptCommandBuilder
{
    public static PreparedProcessCommand Prepare(PreparedProcessCommand scriptCommand)
    {
        ArgumentNullException.ThrowIfNull(scriptCommand);

        var scriptArguments = scriptCommand.Arguments.Length == 0
            ? string.Empty
            : " " + scriptCommand.Arguments;
        return new PreparedProcessCommand(
            "cmd.exe",
            $"/d /s /c \"\"{scriptCommand.Executable}\"{scriptArguments}\"", scriptCommand.Utf8Errors);
    }
}
