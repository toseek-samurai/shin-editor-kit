using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;
using EditorKit.CSharp;
using EditorKit.JavaScript;
using EditorKit.Json;
using EditorKit.Markdown;

namespace EditorKit.Tests;

public sealed class LanguageExtensionTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private sealed class Provider(params CompletionItem[] items) : ICompletionProvider
    {
        public bool Explicit { get; private set; }
        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        {
            Explicit = request.IsExplicit;
            return new(ImmutableArray.Create(items));
        }
    }

    private sealed class Reports : IProgress<ImmutableArray<CompletionItem>>
    {
        public List<ImmutableArray<CompletionItem>> Batches { get; } = [];
        public void Report(ImmutableArray<CompletionItem> value) => Batches.Add(value);
    }

    [Fact]
    public void SelectOrInsertPreservesSpellingAndUsesEditorOffsets()
    {
        const string initial = "{\r\n  \"title\":\"\u6771\U0001F30A\", \"inner\":{\"a\":1}, \"n\":1.20\r\n}";
        var document = new EditorDocument(initial);
        var seed = JsonElement.Parse("[true,42]");
        var result = JsonLanguage.SelectOrInsertProperty(document, "a", seed);
        Assert.True(result.HasValue);
        var (from, to) = result.Value;
        Assert.Equal("[true,42]", document.GetText(from, to));
        Assert.Contains("1.20,\r\n  \"a\": [true,42]", document.GetText());
        var snapshot = document.Snapshot;
        Assert.Equal(result, JsonLanguage.SelectOrInsertProperty(document, "a", default));
        Assert.Same(snapshot, document.Snapshot);
        var readOnly = EditorDocument.ReadOnly(snapshot);
        Assert.Null(JsonLanguage.SelectOrInsertProperty(readOnly, "missing", seed));
        Assert.Equal(result, JsonLanguage.SelectOrInsertProperty(readOnly, "a", seed));
        document.Undo();
        Assert.Equal(initial, document.GetText());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":1,\"nested\":{\"k\":1,\"k\":2}}")]
    public void InvalidObjectsAreNeverEdited(string source)
    {
        var document = new EditorDocument(source);
        var original = document.Snapshot;
        Assert.Null(JsonLanguage.SelectOrInsertProperty(document, "a", JsonElement.Parse("false")));
        Assert.Same(original, document.Snapshot);
    }

    [Fact]
    public async Task ProgressiveSourcesKeepOrderAndDoNotMergeDistinctActions()
    {
        var first = new CompletionItem("word", default, "local");
        var second = first with { InsertText = "global" };
        var provider = new CompletionSources(new Provider(first), new Provider(first, second));
        var reports = new Reports();
        var result = await provider.CompleteAsync(new(new EditorDocument().Snapshot, 0), reports, Stop);
        Assert.Equal(first, Assert.Single(Assert.Single(reports.Batches)));
        Assert.Equal([first, second], result);
    }

    [Fact]
    public async Task LocalReferencesShareCompletionValidationAndExplicitAlternatives()
    {
        var json = JsonLanguage.Create("""
            {"$defs":{"a/b":{"type":"string","enum":["red","green"]}},
             "properties":{"a":{"$ref":"#/$defs/a~1b"},"b":{"$ref":"#/$defs/a~1b"}}}
            """);
        var doc = new EditorDocument("""{"a":"purple","b":"red"}""");
        var issue = Assert.Single((await json.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop)).Diagnostics);
        Assert.Null(issue.Fix);
        Assert.Equal(2, issue.Alternatives.Length);
        Assert.True(issue.Alternatives[1].TryApply(doc));
        Assert.Equal("""{"a":"green","b":"red"}""", doc.GetText());
        Assert.False(issue.Alternatives[0].TryApply(doc));
        var source = new EditorDocument("""{"b": """).Snapshot;
        var items = await json.Completion!.CompleteAsync(new(source, source.Length), Stop);
        Assert.Contains(items, i => i.InsertText.Contains("green"));
    }

    [Theory]
    [InlineData("""{"$defs":{"loop":{"$ref":"#/$defs/loop"}}}""")]
    [InlineData("""{"$ref":"#/$defs/unknown"}""")]
    [InlineData("""{"$ref":"file:///schema"}""")]
    public void InvalidReferencesAreRejectedBeforeAnalysis(string schema) =>
        Assert.Throws<NotSupportedException>(() => JsonLanguage.Create(schema));

    [Fact]
    public async Task ValidateArrayLimitsAndUnicodeScalarLength()
    {
        var json = JsonLanguage.Create("""{"minItems":2,"items":{"maxLength":1}}""");
        var doc = new EditorDocument("[\"\U0001F680\"]");
        var result = await json.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Contains("2 items", Assert.Single(result.Diagnostics).Message);
    }

    [Fact]
    public async Task FormatChangesOnlyTheSelectedJsonValueAndRejectsReplays()
    {
        const string body = """{"a":"\u0061","a":1.00e-2,"b":[{}]}""";
        var doc = new EditorDocument("prefix " + body + " suffix");
        var request = new FormatRequest(doc.Snapshot, new(7, body.Length), 2, "\r\n");
        var result = await JsonLanguage.Create().Formatter!.FormatAsync(request, Stop);
        Assert.True(request.TryApply(doc, result));
        Assert.StartsWith("prefix {\r\n  \"a\": \"\\u0061\",\r\n  \"a\": 1.00e-2,", doc.GetText());
        Assert.EndsWith("}\u0020suffix", doc.GetText());
        Assert.False(request.TryApply(doc, result));
        doc.Undo();
        Assert.Equal("prefix " + body + " suffix", doc.GetText());
        var invalid = new FormatRequest(doc.Snapshot, new(7, 3), 2, "\n");
        Assert.Null(await JsonLanguage.Create().Formatter!.FormatAsync(invalid, Stop));
    }

    [Fact]
    public async Task TemplateEncodingMapsEveryFieldAndRejectsAnImportInsideAHole()
    {
        const string original = "sql`ab${id}x`";
        var doc = new EditorDocument(original);
        using var view = new EditorSession(doc);
        var item = new CompletionItem("snippet", new(3, 1), "a$\nword", Placeholder: new(0, 2))
        {
            AdditionalStops = [new(3, 4)], AdditionalEdits = [new(default, default, "!")]
        };
        var invalid = item with { AdditionalEdits = [new(new(0, 2), new(0, 3), "!")] };
        var provider = new Provider(invalid, item);
        var language = JavaScriptLanguage.Create("sql", new(Completion: provider));
        var request = new CompletionRequest(doc.Snapshot, original.IndexOf('x') + 1) { IsExplicit = true };
        view.MoveTo(doc.Snapshot.GetPoint(request.Offset));
        var proposal = Assert.Single(await language.Completion!.CompleteAsync(request, Stop));
        Assert.True(provider.Explicit);
        Assert.True(request.TryApply(view, proposal));
        Assert.Equal(original.Replace("ab", "!ab").Replace("x", "a\\$\\nword"), doc.GetText());
        Assert.Equal("a\\$", view.SelectedText);
        Assert.True(view.MoveSnippet());
        Assert.Equal("word", view.SelectedText);
        view.Undo();
        Assert.Equal(original, doc.GetText());
    }

    [Fact]
    public async Task RoslynFormattingAndProjectedServicesUseHostCoordinates()
    {
        var cs = CSharpLanguage.Create();
        const string text = "class C{int Foo(int a)=>a; int Bar()=>Foo(1);}";
        var doc = new EditorDocument(text);
        var formatted = await cs.Formatter!.FormatAsync(new(doc.Snapshot, new(0, text.Length), 2, "\n"), Stop);
        Assert.Contains("int Foo(int a) => a;", formatted);
        var notebook = MarkdownLanguage.Create(("cs", cs));
        var host = new EditorDocument("header\n~~~cs\n" + text + "\n~~~\n").Snapshot;
        int call = host.GetText().LastIndexOf("Foo", StringComparison.Ordinal);
        var result = await notebook.Navigation!.GetTargetsAsync(host, call, Stop);
        Assert.Equal(host.GetText().IndexOf("Foo", StringComparison.Ordinal), result!.Definition!.Value.Start);
        var signature = await notebook.Signatures!.GetSignatureAsync(host, call + 4, Stop);
        Assert.Contains("Foo", signature!.Label);
        Assert.Null(await notebook.Navigation.GetTargetsAsync(host, 1, Stop));
    }
}
