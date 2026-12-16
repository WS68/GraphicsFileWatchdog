using GraphicsFileWatchdog.Core;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class ArgumentTemplateParserTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("  \t", 0)]
    [InlineData("one two", 2)]
    [InlineData("\"\"", 1)]
    [InlineData("one \"two three\"", 2)]
    [InlineData("'single quoted'", 2)]
    [InlineData("a\\\"b", 1)]
    [InlineData("a\\\\\"b c\"", 1)]
    [InlineData("%%", 1)]
    [InlineData("%f%d%n.svg", 1)]
    [InlineData("%f%f %% %%f %e%e", 4)]
    public void Tokenizes_common_grammar_cases(string template, int expectedCount) =>
        Assert.Equal(expectedCount, ArgumentTemplateParser.Parse(template).Tokens.Count);

    [Fact]
    public void Preserves_empty_token_literal_percent_and_macro_parts()
    {
        var parsed = ArgumentTemplateParser.Parse("\"\" %% %f");
        Assert.Empty(parsed.Tokens[0].Parts);
        Assert.Equal(new ArgumentTemplatePart(ArgumentTemplatePartKind.Literal, "%"), parsed.Tokens[1].Parts[0]);
        Assert.Equal(new ArgumentTemplatePart(ArgumentTemplatePartKind.Macro, "f"), parsed.Tokens[2].Parts[0]);
    }

    [Fact]
    public void Keeps_repeated_and_adjacent_macro_parts_in_template_order()
    {
        var parsed = ArgumentTemplateParser.Parse("%f%f %% %e%e");

        Assert.Equal(new[]
        {
            new ArgumentTemplatePart(ArgumentTemplatePartKind.Macro, "f"),
            new ArgumentTemplatePart(ArgumentTemplatePartKind.Macro, "f")
        }, parsed.Tokens[0].Parts);
        Assert.Equal(new ArgumentTemplatePart(ArgumentTemplatePartKind.Literal, "%"), parsed.Tokens[1].Parts[0]);
        Assert.Equal(new[]
        {
            new ArgumentTemplatePart(ArgumentTemplatePartKind.Macro, "e"),
            new ArgumentTemplatePart(ArgumentTemplatePartKind.Macro, "e")
        }, parsed.Tokens[2].Parts);
    }

    [Theory]
    [InlineData("%x", "Unknown macro")]
    [InlineData("%", "Incomplete percent")]
    [InlineData("\"unfinished", "Unterminated double quote")]
    public void Reports_clear_errors_with_position(string template, string expected)
    {
        var exception = Assert.Throws<ArgumentTemplateException>(() => ArgumentTemplateParser.Parse(template));
        Assert.Contains(expected, exception.Message);
        Assert.True(exception.Position >= 0);
    }
}
