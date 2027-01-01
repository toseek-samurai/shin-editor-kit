using EditorKit.Core;
using EditorKit.Grammars;

namespace EditorKit.Workspace.Tests;

public sealed class GrammarTests
{
    private static readonly GrammarCatalog Catalog = new();

    [Theory]
    [InlineData(".py", "def answer():\r\n    return 42")]
    [InlineData(".go", "package main\nvar value = 42")]
    [InlineData(".rs", "fn main() { let value = 42; }")]
    [InlineData(".java", "class Demo { int value = 42; }")]
    [InlineData(".rb", "def answer\n  42\nend")]
    [InlineData(".lua", "local answer = 42")]
    [InlineData(".yaml", "answer: 42")]
    [InlineData(".cpp", "int answer = 42;")]
    [InlineData(".ts", "const answer: number = 42;")]
    [InlineData(".cs", "int answer = 42;")]
    public async Task MapsBundledGrammarTokensAndKeepsSemanticServicesAbsent(string extension, string text)
    {
        var language = Catalog.ForExtension(extension);
        var snapshot = new EditorDocument(text).Snapshot;
        var report = await language.Analyzer!.AnalyzeAsync(snapshot, TestContext.Current.CancellationToken);
        Assert.Empty(report.Diagnostics);
        Assert.Contains(report.Tokens, t => t.Kind == TokenKind.Number && t.Span.Contains(text.IndexOf("42", StringComparison.Ordinal)));
        Assert.False(report.HasDiagnosticReport);
        Assert.Null(language.Completion);
    }

    [Fact]
    public async Task KeepsLineStateWithinOneRevisionAndHonorsLimits()
    {
        // Always exercise a cold registry, independently of the theory order.
        var analyzer = new GrammarCatalog().ForExtension(".cpp").Analyzer!;
        var token = TestContext.Current.CancellationToken;
        var a = await analyzer.AnalyzeAsync(new EditorDocument("/* one\r\ntwo */\n").Snapshot, token);
        Assert.Empty(a.Diagnostics);
        Assert.Contains(a.Tokens, t => t.Kind == TokenKind.Comment && t.Span.Contains(8));
        var b = await analyzer.AnalyzeAsync(new EditorDocument("int two;").Snapshot, token);
        Assert.Empty(b.Diagnostics);
        Assert.DoesNotContain(b.Tokens, t => t.Kind == TokenKind.Comment);
        var big = await analyzer.AnalyzeAsync(new EditorDocument(new string('x', 20_000)).Snapshot, token);
        Assert.Equal("grammar.unavailable", Assert.Single(big.Diagnostics).Code);
    }
}
