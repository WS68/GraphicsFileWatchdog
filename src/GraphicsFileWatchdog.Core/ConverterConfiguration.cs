using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace GraphicsFileWatchdog.Core;

public sealed record ConverterDefinition(string Executable, string ArgumentTemplate, ParsedArgumentTemplate ParsedTemplate, bool Utf8Errors = false);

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

    public static ConverterConfiguration Load(string applicationDirectory, string watchedRoot)
    {
        var localPath = Path.Combine(watchedRoot, ".gfwdog.json");
        if (!File.Exists(localPath) && !Directory.Exists(localPath)) return Load(applicationDirectory);

        var local = LoadLayer(localPath, allowEmpty: true, allowIgnoreGlobals: true);
        if (local.IgnoreGlobals) return new ConverterConfiguration(local.Converters);

        var global = LoadLayer(Path.Combine(applicationDirectory, "settings.json"), allowEmpty: false, allowIgnoreGlobals: false);
        var merged = new Dictionary<string, ConverterDefinition>(global.Converters, StringComparer.OrdinalIgnoreCase);
        foreach (var extension in local.Converters)
            merged[extension.Key] = extension.Value;
        foreach (var extension in local.DisabledExtensions)
            merged.Remove(extension);
        return new ConverterConfiguration(merged);
    }

    public static ConverterConfiguration LoadFile(string configurationPath)
    {
        var layer = LoadLayer(configurationPath, allowEmpty: false, allowIgnoreGlobals: false);
        return new ConverterConfiguration(layer.Converters);
    }

    private static ConfigurationLayer LoadLayer(string configurationPath, bool allowEmpty, bool allowIgnoreGlobals)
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
            return Parse(document.RootElement, allowEmpty, allowIgnoreGlobals);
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

    private static ConfigurationLayer Parse(JsonElement root, bool allowEmpty, bool allowIgnoreGlobals)
    {
        RequireKind(root, JsonValueKind.Object, "root must be an object");
        EnsureProperties(root, allowIgnoreGlobals ? ["extensions", "ignoreGlobals"] : ["extensions"]);
        var ignoreGlobals = false;
        if (root.TryGetProperty("ignoreGlobals", out var ignoreProperty))
        {
            if (!allowIgnoreGlobals)
                throw Invalid("unknown property 'ignoreGlobals'");
            if (ignoreProperty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("'ignoreGlobals' must be a boolean");
            ignoreGlobals = ignoreProperty.GetBoolean();
        }
        if (!root.TryGetProperty("extensions", out var extensions))
            throw Invalid("required property 'extensions' is missing");
        RequireKind(extensions, JsonValueKind.Object, "'extensions' must be an object");

        var converters = new Dictionary<string, ConverterDefinition>(StringComparer.OrdinalIgnoreCase);
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in extensions.EnumerateObject())
        {
            var key = extension.Name;
            if (string.IsNullOrEmpty(key) || key.Contains('.') || key.Any(char.IsWhiteSpace) || key.IndexOfAny(['/', '\\', '*', '?']) >= 0)
                throw Invalid($"invalid extension key '{key}'");
            if (!seenExtensions.Add(key))
                throw Invalid($"duplicate extension key '{key}' (extension matching is case-insensitive)");
            if (extension.Value.ValueKind == JsonValueKind.Null && allowIgnoreGlobals)
            {
                disabled.Add(key);
                continue;
            }
            if (!converters.TryAdd(key, ParseConverter(extension.Value, key)))
                throw Invalid($"duplicate extension key '{key}' (extension matching is case-insensitive)");
        }

        if (!allowEmpty && converters.Count == 0)
            throw Invalid("'extensions' must contain at least one converter");
        return new ConfigurationLayer(converters, disabled, ignoreGlobals);
    }

    private sealed record ConfigurationLayer(Dictionary<string, ConverterDefinition> Converters,
        HashSet<string> DisabledExtensions, bool IgnoreGlobals);

    private static ConverterDefinition ParseConverter(JsonElement element, string extension)
    {
        RequireKind(element, JsonValueKind.Object, $"converter for '{extension}' must be an object");
        EnsureProperties(element, "exe", "args", "utf8errors");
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
        var utf8Errors = false;
        if (element.TryGetProperty("utf8errors", out var encoding))
        {
            if (encoding.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid($"'utf8errors' for '{extension}' must be a boolean");
            utf8Errors = encoding.GetBoolean();
        }
        try
        {
            return new ConverterDefinition(executable, argumentTemplate, ArgumentTemplateParser.Parse(argumentTemplate), utf8Errors);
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
