using System.Text;
using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class ConverterConfigurationTests : IDisposable
{
    [Theory]
    [InlineData("", false)]
    [InlineData(",\"utf8errors\":false", false)]
    [InlineData(",\"utf8errors\":true", true)]
    public void Error_encoding_option_is_propagated_to_commands(string option, bool expected)
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"converter.cmd\",\"args\":\"\"" + option + "}}}");
        var config = ConverterConfiguration.Load(_directory);
        var prepared = config.PrepareProcessForFile(Path.Combine(_directory, "file.x"), _directory, _directory);
        Assert.Equal(expected, config.Converters["x"].Utf8Errors);
        Assert.Equal(expected, prepared.Utf8Errors);
        Assert.Equal(expected, WindowsScriptCommandBuilder.Prepare(prepared).Utf8Errors);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("\"true\"")]
    public void Error_encoding_option_rejects_non_boolean_values(string value)
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\",\"utf8errors\":" + value + "}}}");
        Assert.Contains("utf8errors", Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory)).Reason);
    }

    [Fact]
    public void Local_replacement_does_not_inherit_error_encoding()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"global\",\"args\":\"\",\"utf8errors\":true}}}");
        File.WriteAllText(Path.Combine(_directory, ".gfwdog.json"), "{\"extensions\":{\"x\":{\"exe\":\"local\",\"args\":\"\"}}}");
        Assert.False(ConverterConfiguration.Load(_directory, _directory).Converters["x"].Utf8Errors);
    }

    [Fact]
    public void Duplicate_error_encoding_option_is_rejected()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\",\"utf8errors\":true,\"utf8errors\":false}}}");
        Assert.Contains("duplicate property 'utf8errors'", Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory)).Reason);
    }
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "GraphicsFileWatchdog config tests " + Guid.NewGuid().ToString("N"));
    private string ConfigPath => Path.Combine(_directory, "settings.json");

    public ConverterConfigurationTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void Loads_specification_example_and_matches_last_extension_case_insensitively()
    {
        Write("""{"extensions":{"puml":{"exe":"java","args":"plantuml.jar %f -tsvg"},"drawio":{"exe":"C:\\Program Files\\Drawio\\drawio.exe","args":"%f -export %d%n.svg"}}}""");

        var configuration = ConverterConfiguration.Load(_directory);

        Assert.True(configuration.TryGetConverterForFile("diagram.PUML", out var converter));
        Assert.Equal("java", converter!.Executable);
        Assert.Equal("plantuml.jar %f -tsvg", converter.ArgumentTemplate);
        Assert.True(configuration.TryGetConverterForFile("drawing.drawio", out _));
        Assert.False(configuration.TryGetConverterForFile("archive.tar", out _));
    }

    [Fact]
    public void Local_configuration_replaces_global_and_null_disables_global_extensions_case_insensitively()
    {
        Write("{\"extensions\":{\"puml\":{\"exe\":\"global\",\"args\":\"%f\"},\"drawio\":{\"exe\":\"draw\",\"args\":\"\"}}}");
        File.WriteAllText(Path.Combine(_directory, ".gfwdog.json"),
            "{\"extensions\":{\"PUML\":{\"exe\":\"local\",\"args\":\"%n\"},\"drawio\":null}}");

        var configuration = ConverterConfiguration.Load(_directory, _directory);

        Assert.Equal("local", configuration.Converters["puml"].Executable);
        Assert.False(configuration.TryGetConverterForFile("drawing.drawio", out _));
    }

    [Fact]
    public void Ignore_globals_allows_missing_global_file_and_empty_local_configuration()
    {
        File.WriteAllText(Path.Combine(_directory, ".gfwdog.json"), "{\"ignoreGlobals\":true,\"extensions\":{}}");

        var configuration = ConverterConfiguration.Load(_directory, _directory);

        Assert.Empty(configuration.Converters);
    }

    [Theory]
    [InlineData("{\"extensions\":{}}")]
    [InlineData("{\"ignoreGlobals\":false,\"extensions\":{}}")]
    public void Empty_local_configuration_without_ignore_requires_global_configuration(string local)
    {
        File.WriteAllText(Path.Combine(_directory, ".gfwdog.json"), local);

        Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory, _directory));
    }

    [Fact]
    public void Local_ignore_globals_must_be_boolean()
    {
        File.WriteAllText(Path.Combine(_directory, ".gfwdog.json"), "{\"ignoreGlobals\":1,\"extensions\":{}}");

        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory, _directory));

        Assert.Equal(Path.GetFullPath(Path.Combine(_directory, ".gfwdog.json")), exception.ConfigurationPath);
        Assert.Contains("ignoreGlobals", exception.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Accepts_empty_argument_template()
    {
        Write("""{"extensions":{"x":{"exe":"tool","args":""}}}""");

        Assert.Equal(string.Empty, ConverterConfiguration.Load(_directory).Converters["x"].ArgumentTemplate);
    }

    [Theory]
    [InlineData("%unknown", "unknown")]
    [InlineData("%", "Incomplete")]
    [InlineData("\"unterminated", "Unterminated")]
    public void Configuration_load_validates_argument_template(string args, string error)
    {
        Write($"{{\"extensions\":{{\"x\":{{\"exe\":\"tool\",\"args\":\"{args.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"}}}}}}");
        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));
        Assert.Contains("args", exception.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(error, exception.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFullPath(ConfigPath), exception.ConfigurationPath);
    }

    [Fact]
    public void Expands_macros_once_to_argument_vector_and_preserves_extension_case()
    {
        var launch = Path.Combine(_directory, "launch");
        var nested = Path.Combine(launch, "nested folder");
        Directory.CreateDirectory(nested);
        Write("{\"extensions\":{\"png\":{\"exe\":\"tool\",\"args\":\"%f %n %d %s %e %d%n.svg %% %%f %f\"}}}");
        var configuration = ConverterConfiguration.Load(_directory);

        var actual = configuration.ExpandArgumentsForFile(Path.Combine(nested, "圖 像.PnG"), launch);
        var full = Path.GetFullPath(Path.Combine(nested, "圖 像.PnG"));
        Assert.Equal(new[] { full, "圖 像", Path.GetFullPath(nested) + Path.DirectorySeparatorChar,
            "nested folder" + Path.DirectorySeparatorChar, ".PnG", Path.GetFullPath(nested) + Path.DirectorySeparatorChar + "圖 像.svg", "%", "%f", full }, actual);
    }

    [Fact]
    public void Prepares_simple_process_command_with_whole_file_tokens_and_space_grouping()
    {
        Write("{\"extensions\":{\"puml\":{\"exe\":\"converter\",\"args\":\"%f %n.svg %d%n%f %% \\\"plain value\\\" \\\"\\\"\"}}}");
        var configuration = ConverterConfiguration.Load(_directory);
        var launch = Path.Combine(_directory, "launch");
        var nested = Path.Combine(launch, "nested folder");
        Directory.CreateDirectory(nested);
        var input = Path.Combine(nested, "圖 像.puml");

        var prepared = configuration.PrepareProcessForFile(input, launch, _directory);

        Assert.Equal("converter", prepared.Executable);
        Assert.Equal($"\"{Path.GetFullPath(input)}\" \"圖 像.svg\" \"{Path.GetFullPath(nested)}{Path.DirectorySeparatorChar}圖 像{Path.GetFullPath(input)}\" % \"plain value\" \"\"", prepared.Arguments);
    }

    [Fact]
    public void Does_not_quote_template_syntax_or_treat_literal_percent_as_file_and_normalizes_explicit_relative_executable()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"tools/converter.exe\",\"args\":\"%\u0025 %%f bare\"}}}");
        var configuration = ConverterConfiguration.Load(_directory);

        var prepared = configuration.PrepareProcessForFile(Path.Combine(_directory, "file.x"), _directory, _directory);

        Assert.Equal(Path.GetFullPath(Path.Combine(_directory, "tools/converter.exe")), prepared.Executable);
        Assert.Equal("% %f bare", prepared.Arguments);
    }

    [Fact]
    public void Leaves_bare_executable_name_unchanged()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"converter\",\"args\":\"\"}}}");

        var prepared = ConverterConfiguration.Load(_directory).PrepareProcessForFile(Path.Combine(_directory, "file.x"), _directory, _directory);

        Assert.Equal("converter", prepared.Executable);
        Assert.Equal(string.Empty, prepared.Arguments);
    }

    [Theory]
    [InlineData("null", "root")]
    [InlineData("[]", "root")]
    [InlineData("{\"extensions\":null}", "extensions")]
    [InlineData("{\"extensions\":[{\"x\":{\"exe\":\"tool\",\"args\":\"\"}}]}", "extensions")]
    [InlineData("{\"extensions\":{\"x\":null}}", "converter")]
    [InlineData("{\"extensions\":{\"x\":[]}}", "converter")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":true,\"args\":\"\"}}}", "exe")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":false}}}", "args")]
    public void Rejects_wrong_json_value_kinds_with_reason(string json, string reason)
    {
        Write(json);

        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));

        Assert.Equal(Path.GetFullPath(ConfigPath), exception.ConfigurationPath);
        Assert.Contains(reason, exception.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("\"\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\".x\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\"x.y\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\"x y\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\"x/y\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\"x\\\\y\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\"x*\":{\"exe\":\"tool\",\"args\":\"\"}")]
    [InlineData("\"x?\":{\"exe\":\"tool\",\"args\":\"\"}")]
    public void Rejects_invalid_extension_key_forms(string property)
    {
        Write("{\"extensions\":{" + property + "}}");

        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));

        Assert.Equal(Path.GetFullPath(ConfigPath), exception.ConfigurationPath);
        Assert.Contains("extension key", exception.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rejects_duplicate_properties_at_nested_converter_object()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"first\",\"exe\":\"second\",\"args\":\"\"}}}");

        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));

        Assert.Equal(Path.GetFullPath(ConfigPath), exception.ConfigurationPath);
        Assert.Contains("duplicate property 'exe'", exception.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_utf8_sequences_and_unreadable_configuration_path_report_path_and_reason()
    {
        foreach (var bytes in new[] { new byte[] { 0x7b, 0xc3, 0x28, 0x7d }, new byte[] { 0x7b, 0xe2, 0x82 } })
        {
            File.WriteAllBytes(ConfigPath, bytes);
            var invalidUtf8 = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));
            Assert.Equal(Path.GetFullPath(ConfigPath), invalidUtf8.ConfigurationPath);
            Assert.Contains("UTF-8", invalidUtf8.Reason, StringComparison.OrdinalIgnoreCase);
        }

        var directoryPath = Path.Combine(_directory, "directory-as-settings.json");
        Directory.CreateDirectory(directoryPath);
        var inaccessible = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.LoadFile(directoryPath));
        Assert.Equal(Path.GetFullPath(directoryPath), inaccessible.ConfigurationPath);
        Assert.False(string.IsNullOrWhiteSpace(inaccessible.Reason));
    }

    [Fact]
    public void Normalizes_explicit_relative_program_once_from_application_not_watched_root()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\".\\\\tools\\\\..\\\\bin\\\\converter.exe\",\"args\":\"\"}}}");
        var app = Path.Combine(_directory, "application");
        var watched = Path.Combine(_directory, "watched root");
        var launch = Path.Combine(_directory, "launch");

        var prepared = ConverterConfiguration.Load(_directory).PrepareProcessForFile(
            Path.Combine(watched, "input.x"), launch, app);

        Assert.Equal(Path.GetFullPath(Path.Combine(app, "bin", "converter.exe")), prepared.Executable);
        Assert.Equal(string.Empty, prepared.Arguments);
    }

    [Fact]
    public void Preserves_configured_full_program_name_without_existence_or_suffix_probe()
    {
        var fullProgramName = Path.Combine(_directory, "program directory", "converter.custom");
        Write("{\"extensions\":{\"x\":{\"exe\":" + System.Text.Json.JsonSerializer.Serialize(fullProgramName) + ",\"args\":\"\"}}}");

        var prepared = ConverterConfiguration.Load(_directory).PrepareProcessForFile(
            Path.Combine(_directory, "input.x"), _directory, Path.Combine(_directory, "application"));

        Assert.Equal(fullProgramName, prepared.Executable);
        Assert.False(File.Exists(fullProgramName));
        Assert.Equal(string.Empty, prepared.Arguments);
    }

    [Fact]
    public void Same_launch_parent_has_empty_relative_macro_and_absolute_directory_has_one_separator()
    {
        Write("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"%s %d\"}}}");
        var configuration = ConverterConfiguration.Load(_directory);

        var actual = configuration.ExpandArgumentsForFile(Path.Combine(_directory, "file.x"), _directory);

        Assert.Equal(string.Empty, actual[0]);
        Assert.Equal(Path.GetFullPath(_directory) + Path.DirectorySeparatorChar, actual[1]);
    }

    [Fact]
    public void Relative_macro_for_parent_outside_launch_includes_parent_segments()
    {
        var launch = Path.Combine(_directory, "launch");
        Directory.CreateDirectory(launch);
        Write("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"%s\"}}}");
        var configuration = ConverterConfiguration.Load(_directory);

        var actual = configuration.ExpandArgumentsForFile(Path.Combine(_directory, "file.x"), launch);

        Assert.Equal(".." + Path.DirectorySeparatorChar, actual[0]);
    }

    [Fact]
    public void Expands_paths_from_a_different_watched_root_without_resplitting_or_dropping_parent_segments()
    {
        var launch = Path.Combine(_directory, "launch");
        var watchedRoot = Path.Combine(_directory, "watched root");
        var nested = Path.Combine(watchedRoot, "nested folder");
        Directory.CreateDirectory(launch);
        Directory.CreateDirectory(nested);
        Write("{\"extensions\":{\"png\":{\"exe\":\"tool\",\"args\":" +
            System.Text.Json.JsonSerializer.Serialize("pre%f-suf %f %n.svg %d%n%e %s %%f \"\"") + "}}}");
        var configuration = ConverterConfiguration.Load(_directory);
        var input = Path.Combine(nested, "圖 像.PnG");
        var fullInput = Path.GetFullPath(input);
        var fullNested = Path.GetFullPath(nested);
        var relativeParent = Path.GetRelativePath(launch, nested);
        var relativeWithSeparator = relativeParent + Path.DirectorySeparatorChar;

        var actual = configuration.ExpandArgumentsForFile(input, launch);
        var prepared = configuration.PrepareProcessForFile(input, launch, _directory);

        Assert.Equal(new[]
        {
            "pre" + fullInput + "-suf", fullInput, "圖 像.svg",
            fullNested + Path.DirectorySeparatorChar + "圖 像.PnG",
            relativeWithSeparator, "%f", string.Empty
        }, actual);
        Assert.Equal($"\"pre{fullInput}-suf\" \"{fullInput}\" \"圖 像.svg\" " +
            $"\"{fullNested}{Path.DirectorySeparatorChar}圖 像.PnG\" \"{relativeWithSeparator}\" %f \"\"", prepared.Arguments);
        Assert.NotEqual("." + Path.DirectorySeparatorChar, actual[4]);
    }

    [Fact]
    public void Different_volumes_fail_only_if_relative_macro_is_used()
    {
        Assert.True(OperatingSystem.IsWindows(), "This test requires Windows drive-path semantics.");
        Assert.NotEqual(Path.GetPathRoot(@"C:\input.x"), Path.GetPathRoot(@"D:\launch"));
        Write("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"%f\"}}}");
        var noRelativeMacro = ConverterConfiguration.Load(_directory);
        var absoluteOnlyArguments = noRelativeMacro.ExpandArgumentsForFile(@"C:\input.x", @"D:\launch");
        Assert.Single(absoluteOnlyArguments);
        Assert.Equal(@"C:\input.x", absoluteOnlyArguments[0]);

        Write("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"%s\"}}}");
        var withRelativeMacro = ConverterConfiguration.Load(_directory);
        var exception = Assert.Throws<ArgumentTemplateExpansionException>(() => withRelativeMacro.ExpandArgumentsForFile(@"C:\input.x", @"D:\launch"));
        Assert.Contains("different volumes", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("//comment\n{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\"}}}", "invalid")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\",}}}", "trailing")]
    [InlineData("{\"extensions\":{},\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\"}}}", "duplicate")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\",\"args\":\"x\"}}}", "duplicate")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\",\"extra\":true}}}", "unknown")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\"}}}", "args")]
    [InlineData("{\"extensions\":{}}", "at least one")]
    [InlineData("{\"extensions\":{\"bad.key\":{\"exe\":\"tool\",\"args\":\"\"}}}", "extension key")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":12,\"args\":\"\"}}}", "exe")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":12}}}", "args")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\"}},\"other\":1}", "unknown")]
    [InlineData("{\"extensions\":{\"x\":{\"exe\":\"tool\",\"args\":\"\"}},}", "trailing")]
    [InlineData("{extensions:{}}", "JSON")]
    public void Rejects_invalid_configuration_with_full_path_and_reason(string json, string reason)
    {
        Write(json);

        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));

        Assert.Equal(Path.GetFullPath(ConfigPath), exception.ConfigurationPath);
        Assert.Contains(Path.GetFullPath(ConfigPath), exception.Message);
        Assert.Contains(reason, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rejects_extensions_that_differ_only_by_case()
    {
        Write("""{"extensions":{"puml":{"exe":"one","args":""},"PUML":{"exe":"two","args":""}}}""");

        Assert.Contains("case-insensitive", Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory)).Message);
    }

    [Fact]
    public void Rejects_invalid_utf8_and_reports_configuration_path()
    {
        File.WriteAllBytes(ConfigPath, [0x7b, 0xff, 0x7d]);

        var exception = Assert.Throws<ConfigurationLoadException>(() => ConverterConfiguration.Load(_directory));

        Assert.Equal(Path.GetFullPath(ConfigPath), exception.ConfigurationPath);
        Assert.Contains("UTF-8", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private void Write(string json) => File.WriteAllText(ConfigPath, json, new UTF8Encoding(false));

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
