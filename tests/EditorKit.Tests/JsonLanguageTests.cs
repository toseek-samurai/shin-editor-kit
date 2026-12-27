using EditorKit.Core;
using EditorKit.Json;

namespace EditorKit.Tests;

public sealed class JsonLanguageTests
{
    private const string Schema = """
        {
          "type": "object", "additionalProperties": false, "required": ["name"],
          "properties": {
            "count": { "type": "integer" },
            "name": { "type": "string", "description": "Display title" },
            "active": { "type": "boolean", "default": false },
            "lanes": {
              "type": "array", "items": {
                "type": "object", "required": ["theme"],
                "properties": {
                  "theme": { "type": "string", "enum": ["night", "day"] },
                  "title": { "type": "string" }
                }
              }
            }
          }
        }
        """;

    private static readonly EditorLanguage Language = JsonLanguage.Create(Schema);

    private static async Task<LanguageAnalysis> Analyze(string text, EditorLanguage? language = null) =>
        await (language ?? Language).Analyzer!.AnalyzeAsync(new EditorDocument(text).Snapshot, TestContext.Current.CancellationToken);

    private static async Task<(EditorDocument Doc, CompletionRequest Request, CompletionItem[] Items)> Suggest(
        string marked, EditorLanguage? language = null)
    {
        var offset = marked.IndexOf('|');
        var doc = new EditorDocument(marked.Remove(offset, 1));
        var request = new CompletionRequest(doc.Snapshot, offset);
        var items = await (language ?? Language).Completion!.CompleteAsync(request, TestContext.Current.CancellationToken);
        return (doc, request, [.. items]);
    }

    [Fact]
    public async Task ValidDocumentHasExactTokensHoverAndNestedFolds()
    {
        const string text = "{\r\n  \"name\" : \"x\\\"y\",\r\n  \"lanes\": [\r\n    {\"theme\": \"day\"}\r\n  ]\r\n}";
        var analysis = await Analyze(text);
        Assert.Empty(analysis.Diagnostics);
        Assert.Equal([new FoldRange(0, 5), new FoldRange(2, 4)], analysis.Folds);
        var key = analysis.Tokens[0];
        Assert.Equal(TokenKind.Property, key.Kind);
        Assert.Equal("\"name\"", text[key.Span.Start..key.Span.End]);
        Assert.Contains("Display title", analysis.HoverAt(key.Span.Start));
        Assert.Null(analysis.HoverAt(key.Span.End));
        Assert.Equal(1, analysis.FirstTokenAt(key.Span.End));
        Assert.Equal(TokenKind.String, analysis.Tokens[1].Kind);
        Assert.Contains("night", analysis.HoverAt(text.IndexOf("day", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("{\"\\u006eame\":5}", "Expected string.", "5")]
    [InlineData("{\"name\":\"x\",\"extra\":1}", "Unknown property.", "\"extra\"")]
    [InlineData("{\"name\":\"x\",\"lanes\":[{}]}", "Missing required property: theme.", "}")]
    [InlineData("{\"name\":\"x\",\"lanes\":[{\"theme\":\"no\"}]}", "Expected one of", "\"no\"")]
    [InlineData("{\"name\":\"x\",\"name\":\"b\"}", "Duplicate property.", "\"name\"")]
    [InlineData("{\"name\":\"x\",\"count\":-2.01}", "Expected integer.", "-2.01")]
    [InlineData("{\"name\":\"x\",\"count\":1e-60}", "Expected integer.", "1e-60")]
    public async Task SchemaChecksReportOnTheOffendingToken(string text, string message, string expected)
    {
        var problem = Assert.Single((await Analyze(text)).Diagnostics);
        Assert.StartsWith(message, problem.Message);
        Assert.Equal(expected, text[problem.Span.Start..problem.Span.End]);
        Assert.Equal(message.StartsWith("Duplicate", StringComparison.Ordinal)
            ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error, problem.Severity);
    }

    [Fact]
    public async Task SchemaChecksDoNotRoundNumbersOrTreatEscapedKeysAsNew()
    {
        Assert.Empty((await Analyze("""{"\u006Eame":"x","count":2.001e3}""")).Diagnostics);
        Assert.Empty((await Analyze("""{"name":"x","count":100e-2}""")).Diagnostics);
        Assert.Empty((await Analyze("""{"name":"x","count":0.00e-100}""")).Diagnostics);
    }

    [Theory]
    [InlineData("{\r\n\"x\":\"\u041b\u0443\u043d\u0430 \ud83c\udf19\", \"a\": !}")]
    [InlineData("{\"a\":1,\r\"x\": !}")]
    [InlineData("[\"\\\"{}\u6c34\", !]")]
    public async Task SyntaxErrorsAreLocalUtf16Ranges(string text)
    {
        var result = await Analyze(text);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal(new TextSpan(text.IndexOf('!'), 1), error.Span);
        Assert.Equal(error.Message, result.HoverAt(error.Span.Start));
        Assert.NotEmpty(result.Tokens);
    }

    [Fact]
    public async Task PartialAndUnsupportedInputsNeverReadExternalSchemas()
    {
        var result = await Analyze("{\"$schema\":\"https://example.invalid\",", JsonLanguage.Create());
        Assert.Single(result.Diagnostics);
        Assert.Contains(result.Tokens, t => t.Kind == TokenKind.Property);
        Assert.Throws<NotSupportedException>(() => JsonLanguage.Create("""{"$ref":"https://example.invalid"}"""));
        Assert.Single((await Analyze("")).Diagnostics);
        Assert.Single((await Analyze("""{"name":"\uD800"}""")).Diagnostics);
        Assert.Single((await Analyze("""{"\uD800":false}""")).Diagnostics);
        Assert.Single((await Analyze("{\"name\":\"\uD800\"}")).Diagnostics);
    }

    [Fact]
    public async Task OnlyOfferMissingKeysAtTheRightDepth()
    {
        var root = await Suggest("""{ | "active":true,"lanes":[{"title":"a","theme":"day"}]}""");
        Assert.Equal(["name", "count"], root.Items.Select(i => i.Label));
        var nested = await Suggest("""{"name":"a","lanes":[{"title":"x"}, {"|","title":"y"}]}""");
        Assert.Equal("theme", Assert.Single(nested.Items).Label);
        var incomplete = await Suggest("""{"lan\u0065s": [ {"th|""");
        Assert.Equal("theme", Assert.Single(incomplete.Items).Label);
        var other = await Suggest("""{"lanes": [ {"theme":"d|ay"}]}""");
        Assert.Equal("\"day\"", Assert.Single(other.Items).InsertText);
        var typed = await Suggest("""{"active":f|}""");
        Assert.Equal("false", Assert.Single(typed.Items).Label);
        Assert.Empty((await Suggest("""{"name":"some {| text"}""")).Items);
    }

    [Theory]
    [InlineData("{\"ac|}", "active", "{\"active\": false}", "false")]
    [InlineData("{\"na|\" : \"Ada\"}", "name", "{\"name\" : \"Ada\"}", "")]
    [InlineData("{\"cou|\"}", "count", "{\"count\": 0}", "0")]
    [InlineData("{\"lan|}", "lanes", "{\"lanes\": []}", "")]
    [InlineData("{\"lanes\":[{\"th|}]}", "theme", "{\"lanes\":[{\"theme\": \"night\"}]}", "night")]
    [InlineData("{| \"active\":false}", "name", "{\"name\": \"\", \"active\":false}", "")]
    public async Task ApplyPreservesNeighborsAndUndoesAtomically(string source, string label, string expected, string selected)
    {
        var (doc, request, items) = await Suggest(source);
        using var view = new EditorSession(doc);
        view.MoveTo(doc.Snapshot.GetPoint(request.Offset));
        Assert.True(request.TryApply(view, items.Single(i => i.Label == label)));
        Assert.Equal(expected, doc.GetText());
        Assert.Equal(selected, view.SelectedText);
        Assert.Equal(1, doc.Version);
        view.Undo();
        Assert.Equal(request.Snapshot.GetText(), doc.GetText());
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public async Task CompletionIsBoundToViewRevisionCaretAndHistoryBudget()
    {
        var (doc, request, items) = await Suggest("{|}");
        var item = items[0];
        using var view = new EditorSession(doc);
        Assert.False(request.TryApply(view, item));
        view.MoveTo(new(0, 1));
        Assert.False(request.TryApply(view, item with { Placeholder = new(-1, 1) }));
        Assert.False(request.TryApply(view, item with { InsertText = new string('x', 2_097_153) }));
        using var pinned = new EditorSession(EditorDocument.ReadOnly(doc.Snapshot));
        pinned.MoveTo(view.Caret);
        Assert.False(request.TryApply(pinned, item));
        view.Insert("x");
        doc.Undo();
        view.MoveTo(new(0, 1));
        Assert.False(request.TryApply(view, item));
    }

    [Theory]
    [InlineData("x\r\ny", 2)]
    [InlineData("e\u0301x", 1)]
    [InlineData("\uD83D\uDE80", 1)]
    public void CannotReplacePartOfAGraphemeOrCrLf(string text, int end)
    {
        using var view = new EditorSession(new(text));
        var request = new CompletionRequest(view.Document.Snapshot, 0);
        Assert.False(request.TryApply(view, new("x", new(0, end), "x")));
        Assert.False(view.Document.CanUndo);
    }

    [Fact]
    public async Task EveryTypingPrefixKeepsRangesInsideTheSnapshot()
    {
        const string original = "{\r\n  \"name\": \"\u041b\u0443\u043d\u0430 \ud83c\udf19 \\\"{}\\\" \\\\ \\u0061\", " +
                                "\"lanes\": [{\"theme\":\"night\"}], \"count\": -2.1E+2,\r\n \"active\":false\r\n}";
        for (int i = 0; i <= original.Length; i++)
        {
            var text = original[..i];
            var result = await Analyze(text);
            int end = 0;
            foreach (var part in result.Tokens)
            {
                Assert.True(part.Span.Fits(i) && part.Span.Start >= end);
                end = part.Span.End;
            }
            Assert.All(result.Diagnostics, d => Assert.True(d.Span.Fits(i)));
            var (_, _, items) = await Suggest(text + "|");
            Assert.All(items, item => Assert.True(item.Replacement.Fits(i) && item.Replacement.End == i));
        }
    }

    [Fact]
    public async Task NoOverwritingUnselectedFollowingValuesOrKeys()
    {
        var between = await Suggest("""{|"active":false}""");
        Assert.DoesNotContain(between.Items, item => item.Label == "active");
        var item = between.Items.Single(i => i.Label == "name");
        Assert.Equal(new TextSpan(1, 0), item.Replacement);
        Assert.EndsWith(",", item.InsertText);
        Assert.Empty((await Suggest("""{"active": | true}""")).Items);
        Assert.Empty((await Suggest("""{"lanes":|[{}]}""")).Items);
        var rename = await Suggest("""{"na|me":"x"}""");
        Assert.Equal("\"name\"", Assert.Single(rename.Items).InsertText);
    }

    [Fact]
    public async Task LimitIsExplicitAndDoesNotParseUnboundedInputs()
    {
        string exact = "\"" + new string('x', 1_048_574) + "\"";
        var analyzed = await Analyze(exact, JsonLanguage.Create());
        Assert.Empty(analyzed.Diagnostics);
        Assert.Equal(new TextSpan(0, exact.Length), Assert.Single(analyzed.Tokens).Span);
        var dense = "[" + string.Concat(Enumerable.Repeat("0,", 70_000)) + "0]";
        var limited = await Analyze(dense);
        Assert.Equal(DiagnosticSeverity.Information, Assert.Single(limited.Diagnostics).Severity);
        Assert.Empty(limited.Tokens);
        Assert.Empty((await Suggest(dense + "|")).Items);
        Assert.Equal(DiagnosticSeverity.Error, Assert.Single((await Analyze(new string('[', 128))).Diagnostics).Severity);
    }

    [Fact]
    public void NeverOfferDefaultsInConflictWithLocalConstraints()
    {
        Assert.Throws<ArgumentException>(() => JsonLanguage.Create("""{"type":"boolean","default":0}"""));
        Assert.Throws<ArgumentException>(() => JsonLanguage.Create("""{"enum":["day","night"],"default":"auto"}"""));
        Assert.Throws<ArgumentException>(() => JsonLanguage.Create("""{"type":"string","enum":[false]}"""));
    }

    [Fact]
    public async Task EachHostOwnsItsSchemaAndBudgets()
    {
        var other = JsonLanguage.Create("""{"properties":{"local":{"type":"boolean"}}}""");
        Assert.Equal("local", Assert.Single((await Suggest("{|}", other)).Items).Label);
        Assert.DoesNotContain((await Suggest("{|}")).Items, i => i.Label == "local");
        var over = new EditorDocument(new string(' ', 1_048_577)).Snapshot;
        Assert.Equal(DiagnosticSeverity.Information, Assert.Single((await Analyze(over.GetText())).Diagnostics).Severity);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Language.Analyzer!.AnalyzeAsync(over, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Language.Completion!.CompleteAsync(new(over, 0), stop.Token));
    }
}
