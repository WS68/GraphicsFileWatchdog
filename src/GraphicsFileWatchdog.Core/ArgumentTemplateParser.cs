namespace GraphicsFileWatchdog.Core;

public enum ArgumentTemplatePartKind
{
    Literal,
    Macro
}

public sealed record ArgumentTemplatePart(ArgumentTemplatePartKind Kind, string Value);

public sealed record ArgumentTemplateToken(IReadOnlyList<ArgumentTemplatePart> Parts);

public sealed record ParsedArgumentTemplate(IReadOnlyList<ArgumentTemplateToken> Tokens);

public sealed record ArgumentExpansionContext(string InputPath, string LaunchDirectory);

public sealed record PreparedProcessCommand(string Executable, string Arguments, bool Utf8Errors = false);

public sealed class ArgumentTemplateException : Exception
{
    public ArgumentTemplateException(string message, int position) : base($"{message} (at position {position})") => Position = position;
    public int Position { get; }
}

public static class ArgumentTemplateParser
{
    private static readonly HashSet<char> Macros = ['f', 'n', 'd', 's', 'e'];

    public static ParsedArgumentTemplate Parse(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var tokens = new List<ArgumentTemplateToken>();
        var parts = new List<ArgumentTemplatePart>();
        var literal = new System.Text.StringBuilder();
        var quoted = false;
        var tokenStarted = false;

        void FlushLiteral()
        {
            if (literal.Length == 0) return;
            parts.Add(new ArgumentTemplatePart(ArgumentTemplatePartKind.Literal, literal.ToString()));
            literal.Clear();
        }

        void EndToken()
        {
            FlushLiteral();
            tokens.Add(new ArgumentTemplateToken(Array.AsReadOnly(parts.ToArray())));
            parts.Clear();
            tokenStarted = false;
        }

        for (var i = 0; i < template.Length;)
        {
            var c = template[i];
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (tokenStarted) EndToken();
                i++;
                continue;
            }

            if (c == '\\')
            {
                var start = i;
                while (i < template.Length && template[i] == '\\') i++;
                var count = i - start;
                if (i < template.Length && template[i] == '"')
                {
                    literal.Append('\\', count / 2);
                    tokenStarted = true;
                    if (count % 2 == 0) quoted = !quoted;
                    else literal.Append('"');
                    i++;
                }
                else
                {
                    literal.Append('\\', count);
                    tokenStarted = true;
                }
                continue;
            }

            if (c == '"')
            {
                quoted = !quoted;
                tokenStarted = true;
                i++;
                continue;
            }

            if (c == '%')
            {
                var position = i;
                if (i + 1 >= template.Length) throw new ArgumentTemplateException("Incomplete percent sequence", position);
                var macro = template[i + 1];
                if (macro == '%')
                {
                    literal.Append('%');
                    tokenStarted = true;
                    i += 2;
                    continue;
                }
                if (!Macros.Contains(macro)) throw new ArgumentTemplateException($"Unknown macro '%{macro}'", position);
                FlushLiteral();
                parts.Add(new ArgumentTemplatePart(ArgumentTemplatePartKind.Macro, macro.ToString()));
                tokenStarted = true;
                i += 2;
                continue;
            }

            literal.Append(c);
            tokenStarted = true;
            i++;
        }

        if (quoted) throw new ArgumentTemplateException("Unterminated double quote", template.Length);
        if (tokenStarted) EndToken();
        return new ParsedArgumentTemplate(Array.AsReadOnly(tokens.ToArray()));
    }

    public static IReadOnlyList<string> Expand(ParsedArgumentTemplate template, ArgumentExpansionContext context)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(context);

        var inputPath = Path.GetFullPath(context.InputPath);
        var launchDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.LaunchDirectory));
        var parent = Path.GetDirectoryName(inputPath)
            ?? throw new ArgumentException("Input path must have a parent directory.", nameof(context));
        var fileName = Path.GetFileName(inputPath);
        var extension = Path.GetExtension(fileName);
        var baseName = extension.Length == 0 ? fileName : fileName[..^extension.Length];
        var absoluteDirectory = EnsureOneTrailingSeparator(Path.GetFullPath(parent));

        // Compute relative paths only when a token actually requests %s.
        string? relativeDirectory = null;
        if (template.Tokens.SelectMany(token => token.Parts).Any(part => part.Kind == ArgumentTemplatePartKind.Macro && part.Value == "s"))
        {
            var relative = Path.GetRelativePath(launchDirectory, parent);
            if (Path.IsPathRooted(relative))
                throw new ArgumentTemplateExpansionException("Macro '%s' cannot represent a relative path between different volumes.");
            relativeDirectory = relative == "." ? string.Empty : EnsureOneTrailingSeparator(relative);
        }

        var arguments = new string[template.Tokens.Count];
        for (var index = 0; index < template.Tokens.Count; index++)
        {
            var value = new System.Text.StringBuilder();
            foreach (var part in template.Tokens[index].Parts)
            {
                if (part.Kind == ArgumentTemplatePartKind.Literal)
                {
                    value.Append(part.Value);
                    continue;
                }

                value.Append(part.Value switch
                {
                    "f" => inputPath,
                    "n" => baseName,
                    "d" => absoluteDirectory,
                    "s" => relativeDirectory!,
                    "e" => extension,
                    _ => throw new InvalidOperationException($"Unsupported parsed macro '{part.Value}'.")
                });
            }
            arguments[index] = value.ToString();
        }

        return Array.AsReadOnly(arguments);
    }

    public static PreparedProcessCommand PrepareProcessCommand(
        ConverterDefinition converter,
        string filePath,
        string launchDirectory,
        string applicationDirectory)
    {
        ArgumentNullException.ThrowIfNull(converter);
        var values = Expand(converter.ParsedTemplate, new ArgumentExpansionContext(filePath, launchDirectory));
        var serialized = new string[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            var token = converter.ParsedTemplate.Tokens[index];
            var isFileArgument = token.Parts.Any(part =>
                part.Kind == ArgumentTemplatePartKind.Macro && part.Value is "f" or "n" or "d" or "s" or "e");
            serialized[index] = SerializeArgument(values[index], isFileArgument);
        }

        var executable = converter.Executable;
        if (!Path.IsPathRooted(executable) && !string.IsNullOrEmpty(Path.GetDirectoryName(executable)))
            executable = Path.GetFullPath(Path.Combine(applicationDirectory, executable));

        return new PreparedProcessCommand(executable, string.Join(" ", serialized), converter.Utf8Errors);
    }

    private static string SerializeArgument(string value, bool isFileArgument)
    {
        _ = isFileArgument; // File and ordinary arguments share the specified simple space-only grouping.
        return value.Length == 0 || value.Contains(' ') ? $"\"{value}\"" : value;
    }

    private static string EnsureOneTrailingSeparator(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return trimmed + Path.DirectorySeparatorChar;
    }
}

public sealed class ArgumentTemplateExpansionException : Exception
{
    public ArgumentTemplateExpansionException(string message) : base(message) { }
}
