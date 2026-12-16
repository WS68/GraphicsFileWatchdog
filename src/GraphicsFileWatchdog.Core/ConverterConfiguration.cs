using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace GraphicsFileWatchdog.Core;

public sealed record ConverterDefinition(string Executable, string ArgumentTemplate, ParsedArgumentTemplate ParsedTemplate);

public sealed class ConverterConfiguration
{
    private readonly IReadOnlyDictionary<string, ConverterDefinition> _converters;

    private ConverterConfiguration(IDictionary<string, ConverterDefinition> converters) =>
        _converters = new ReadOnlyDictionary<string, ConverterDefinition>(converters);

    public IReadOnlyDictionary<string, ConverterDefinition> Converters => _converters;

    public bool TryGetConverterForFile(string filePath, out ConverterDefinition? converter)
    {
        var extension = Path.GetExtension(filePath);
        if (extension.Length > 1 && _converters.TryGetValue(extension[1..], out var found))
        {
            converter = found;
            return true;
        }

        converter = null;
        return false;
    }

    public IReadOnlyList<string> ExpandArgumentsForFile(string filePath, string launchDirectory)
    {
        var fullInputPath = Path.GetFullPath(filePath);
        if (!TryGetConverterForFile(fullInputPath, out var converter))
            throw new ArgumentException($"No converter is configured for '{filePath}'.", nameof(filePath));
        return ArgumentTemplateParser.Expand(converter!.ParsedTemplate, new ArgumentExpansionContext(fullInputPath, launchDirectory));
    }

    public PreparedProcessCommand PrepareProcessForFile(string filePath, string launchDirectory, string applicationDirectory)
    {
        var fullInputPath = Path.GetFullPath(filePath);
        if (!TryGetConverterForFile(fullInputPath, out var converter))
            throw new ArgumentException($"No converter is configured for '{filePath}'.", nameof(filePath));
        return ArgumentTemplateParser.PrepareProcessCommand(converter!, fullInputPath, launchDirectory, applicationDirectory);
    }

    public static ConverterConfiguration Load(string applicationDirectory) =>
        LoadFile(Path.Combine(applicationDirectory, "settings.json"));

    public static ConverterConfiguration LoadFile(string configurationPath)
    {
        var fullPath = Path.GetFullPath(configurationPath);
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            var json = new UTF8Encoding(false, true).GetString(bytes);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
            return Parse(document.RootElement);
        }
        catch (ConfigurationLoadException exception)
        {
            throw new ConfigurationLoadException(fullPath, exception.Reason, exception);
        }
        catch (DecoderFallbackException exception)
        {
            throw new ConfigurationLoadException(fullPath, $"configuration is not valid UTF-8: {exception.Message}", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            throw new ConfigurationLoadException(fullPath, exception.Message, exception);
        }
    }

    private static ConverterConfiguration Parse(JsonElement root)
    {
        RequireKind(root, JsonValueKind.Object, "root must be an object");
        EnsureProperties(root, "extensions");
        if (!root.TryGetProperty("extensions", out var extensions))
            throw Invalid("required property 'extensions' is missing");
        RequireKind(extensions, JsonValueKind.Object, "'extensions' must be an object");

        var converters = new Dictionary<string, ConverterDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in extensions.EnumerateObject())
        {
            var key = extension.Name;
            if (string.IsNullOrEmpty(key) || key.Contains('.') || key.Any(char.IsWhiteSpace) || key.IndexOfAny(['/', '\\', '*', '?']) >= 0)
                throw Invalid($"invalid extension key '{key}'");
            if (!converters.TryAdd(key, ParseConverter(extension.Value, key)))
                throw Invalid($"duplicate extension key '{key}' (extension matching is case-insensitive)");
        }

        if (converters.Count == 0)
            throw Invalid("'extensions' must contain at least one converter");
        return new ConverterConfiguration(converters);
    }

    private static ConverterDefinition ParseConverter(JsonElement element, string extension)
    {
        RequireKind(element, JsonValueKind.Object, $"converter for '{extension}' must be an object");
        EnsureProperties(element, "exe", "args");
        if (!element.TryGetProperty("exe", out var exe))
            throw Invalid($"converter for '{extension}' is missing required property 'exe'");
        if (!element.TryGetProperty("args", out var args))
            throw Invalid($"converter for '{extension}' is missing required property 'args'");
        RequireKind(exe, JsonValueKind.String, $"'exe' for '{extension}' must be a string");
        RequireKind(args, JsonValueKind.String, $"'args' for '{extension}' must be a string");
        var executable = exe.GetString()!;
        if (string.IsNullOrWhiteSpace(executable))
            throw Invalid($"'exe' for '{extension}' must not be empty");
        var argumentTemplate = args.GetString()!;
        try
        {
            return new ConverterDefinition(executable, argumentTemplate, ArgumentTemplateParser.Parse(argumentTemplate));
        }
        catch (ArgumentTemplateException exception)
        {
            throw Invalid($"invalid 'args' template for '{extension}': {exception.Message}");
        }
    }

    private static void EnsureProperties(JsonElement element, params string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw Invalid($"duplicate property '{property.Name}'");
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw Invalid($"unknown property '{property.Name}'");
        }
    }

    private static void RequireKind(JsonElement element, JsonValueKind expected, string reason)
    {
        if (element.ValueKind != expected)
            throw Invalid(reason);
    }

    private static ConfigurationLoadException Invalid(string reason) => new(string.Empty, reason);
}

public sealed class ConfigurationLoadException : Exception
{
    public ConfigurationLoadException(string configurationPath, string reason, Exception? innerException = null)
        : base($"Configuration '{configurationPath}' is invalid: {reason}", innerException)
    {
        ConfigurationPath = configurationPath;
        Reason = reason;
    }

    public string ConfigurationPath { get; }
    public string Reason { get; }
}
