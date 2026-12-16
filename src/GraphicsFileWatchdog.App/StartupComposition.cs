using GraphicsFileWatchdog.Core;

namespace GraphicsFileWatchdog.App;

internal sealed record StartupPreparation(bool IsValid, LaunchContext? Launch,
    ConverterConfiguration? Configuration, StartupDiagnostic? Diagnostic);

/// <summary>Validates all startup inputs before any monitoring service is allowed to start.</summary>
internal static class StartupComposition
{
    internal static StartupPreparation Prepare(string[] arguments, string launchDirectory,
        string applicationDirectory, Func<string, string, ConverterConfiguration> loadConfiguration)
    {
        ArgumentNullException.ThrowIfNull(loadConfiguration);
        if (!LaunchContext.TryCreate(arguments, launchDirectory, applicationDirectory, out var launch, out var diagnostic))
            return new(false, null, null, diagnostic);
        try
        {
            return new(true, launch, loadConfiguration(applicationDirectory, launch!.WatchedRoot), null);
        }
        catch (ConfigurationLoadException exception)
        {
            diagnostic = new StartupDiagnostic(StartupDiagnosticCode.InvalidConfiguration, exception.Message, exception.ConfigurationPath);
            return new(false, null, null, diagnostic);
        }
    }

    internal static bool TryStart(StartupPreparation preparation, Action<LaunchContext, ConverterConfiguration> startServices)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(startServices);
        if (!preparation.IsValid) return false;
        startServices(preparation.Launch!, preparation.Configuration!);
        return true;
    }
}
