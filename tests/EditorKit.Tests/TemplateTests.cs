using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Markdown;
using EditorKit.Sql;

namespace EditorKit.Tests;

public sealed class TemplateTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private static EditorLanguage JavaScript() => JavaScriptLanguage.Create("sql", SqlLanguage.Create(
        new Dictionary<string, string[]> { ["products"] = ["id", "title", "price"], ["users"] = ["id", "email"] }));

    private static async Task<(EditorDocument Doc, CompletionRequest Request, ImmutableArray<CompletionItem> Items)> Suggest(
        string marked, EditorLanguage? language = null)
    {
        int caret = marked.IndexOf('|');
        var doc = new EditorDocument(marked.Remove(caret, 1));
        var request = new CompletionRequest(doc.Snapshot, caret);
        return (doc, request, await (language ?? JavaScript()).Completion!.CompleteAsync(request, Stop));
    }

    [Fact]
    public async Task Context_notice_is_projected_without_an_inline_error()
    {
        var language = JavaScriptLanguage.Create("sql", new EditorLanguage(new ContextNotice()));
        const string text = "const query = sql`select value`;";
        var source = new EditorDocument(text).Snapshot;
        var result = await language.Analyzer!.AnalyzeAsync(source, Stop);
        var item = Assert.Single(result.Notices);
        Assert.Equal(new TextSpan(text.IndexOf("select", StringComparison.Ordinal), 6), item.Span);
        Assert.Empty(result.Diagnostics);
        Assert.Null(language.IndexDiagnostics(source, result.Diagnostics, Stop));
    }

    private sealed class ContextNotice : ILanguageAnalyzer
    {
        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken) =>
            new(new LanguageAnalysis { Notices = [new(new(0, 6), "Catalog unavailable", DiagnosticSeverity.Information)] });
    }

    [Fact]
    public async Task Sql_keyword_action_preserves_host_interpolation_and_literal_text()
    {
        const string text = "const query = sql`select 'from' from products where id = ${id}`;";
        var doc = new EditorDocument(text);
        var provider = JavaScript().CodeActions!;
        int start = text.IndexOf("select", StringComparison.Ordinal);
        var changes = await provider.GetActionsAsync(doc.Snapshot, new(start, "select 'from' from products".Length), Stop);
        var fix = Assert.Single(changes);
        Assert.True(fix.TryApply(doc));
        Assert.Equal("const query = sql`SELECT 'from' FROM products where id = ${id}`;", doc.GetText());
        Assert.False(fix.TryApply(doc));
        doc.Undo();
        Assert.Equal(text, doc.GetText());
    }

    [Fact]
    public async Task SqlAndJavaScriptUseSeparateContexts()
    {
        const string text = "const productId = 7;\nconst q = sql`select p.| from products as p where p.id = ${productId}`;";
        var (doc, request, items) = await Suggest(text);
        Assert.Equal(["id", "title", "price"], items.Select(i => i.Label));
        using var view = new EditorSession(doc);
        view.MoveTo(doc.Snapshot.GetPoint(request.Offset));
        Assert.True(request.TryApply(view, items[1]));
        Assert.Equal(text.Replace("|", "title"), doc.GetText());
        view.Undo();
        Assert.Equal(request.Snapshot.GetText(), doc.GetText());

        var js = await Suggest(text.Replace("|", "title").Replace("${productId}", "${pro|}"));
        var name = Assert.Single(js.Items);
        Assert.Equal("productId", name.Label);
        Assert.Equal("const", name.Detail);
        Assert.Equal("pro", js.Doc.GetText()[name.Replacement.Start..name.Replacement.End]);
    }

    [Theory]
    [InlineData("const q = 'sql`select p.| from products p`';")]
    [InlineData("/* sql`select p.| from products p` */")]
    [InlineData("const q = api.sql`select p.| from products p`;")]
    [InlineData("const q = other`select p.| from products p`;")]
    [InlineData("const q = sql`select 'p.|' from products p`;")]
    [InlineData("const q = sql`select 1 -- p.|\nfrom products p`;")]
    [InlineData("const q = sql`select p.| from products p join users p on p.id = 2`;")]
    [InlineData("const q = sql`select p.| from (select * from products) p`;")]
    public async Task NeverSuggestColumnsOutsideAnUnambiguousReference(string marked)
    {
        Assert.Empty((await Suggest(marked)).Items);
    }

    [Theory]
    [InlineData("const q = sql`select p.t| from products p")]
    [InlineData("const q = sql`select p.t| from products p`;")]
    [InlineData("const q = sql`select ${id}, 'a\\n', p.t| from products p`;")]
    [InlineData("const q = sql`select 'x',\\r\\n p.t| from products p`;")]
    [InlineData("const q = sql`select '\ud83c\udf19',\r\n p.t| from products p`;")]
    [InlineData("const q = sql`select '\\u{1F319}', p.t| from products p`;")]
    [InlineData("const q = sql`select ${sql`select p.t| from products p`}`;")]
    public async Task EscapesNestedAndUnclosedTemplatesKeepExactReplacement(string marked)
    {
        var (doc, req, items) = await Suggest(marked);
        var item = Assert.Single(items);
        Assert.Equal("title", item.InsertText);
        Assert.Equal(new TextSpan(req.Offset - 1, 1), item.Replacement);
        using var view = new EditorSession(doc);
        view.MoveTo(doc.Snapshot.GetPoint(req.Offset));
        Assert.True(req.TryApply(view, item));
        Assert.Equal(marked.Replace("t|", "title"), doc.GetText());
    }

    [Fact]
    public async Task MarkdownJavaScriptAndSqlProjectDiagnosticsTwice()
    {
        const string md = "# \ud83c\udf19\r\n\r\n~~~js\r\nconst x = 5;\r\nconst q = sql`select ${x}, p.titl from products p`;\r\n~~~\r\n";
        var doc = new EditorDocument(md);
        var language = MarkdownLanguage.Create(("js", JavaScript()));
        var result = await language.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        int at = md.IndexOf("titl", StringComparison.Ordinal);
        Assert.Equal("sql", result.LanguageAt(at));
        Assert.Equal("js", result.LanguageAt(md.IndexOf("{x}", StringComparison.Ordinal) + 1));
        Assert.Null(result.LanguageAt(0));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("sql.column", diagnostic.Code);
        Assert.Equal(new TextSpan(at, 4), diagnostic.Span);
        Assert.NotNull(diagnostic.Fix);
        Assert.True(diagnostic.Fix.TryApply(doc));
        Assert.Equal(md.Replace("p.titl", "p.title"), doc.GetText());
        var updated = await language.Analyzer.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Empty(updated.Diagnostics);
        Assert.Equal("products.title", updated.HoverAt(at));
        Assert.False(diagnostic.Fix.TryApply(doc));
        doc.Undo();
        Assert.Equal(md, doc.GetText());
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public async Task NeverExposeOrOverwriteJavaScriptExpressions()
    {
        const string source = "const q = sql`abc ${getValue(23)} def`;";
        var doc = new EditorDocument(source);
        var probe = new Probe();
        var adapter = JavaScriptLanguage.Create("sql", new(probe, probe));
        var result = await adapter.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal("abc ? def", probe.Seen);
        var problem = Assert.Single(result.Diagnostics);
        Assert.Null(problem.Fix);
        Assert.Equal("abc ", source[problem.Span.Start..problem.Span.End]);
        var fragments = result.Tokens.Where(t => t.Hover == "child").ToArray();
        Assert.Equal(["abc ", " def"], fragments.Select(t => source[t.Span.Start..t.Span.End]));
        int inside = source.IndexOf("getValue", StringComparison.Ordinal);
        Assert.Null(result.LanguageAt(inside));
        Assert.Empty(await adapter.Completion!.CompleteAsync(new(doc.Snapshot, inside), Stop));
        Assert.Empty(await adapter.Completion.CompleteAsync(new(doc.Snapshot, source.IndexOf("abc", StringComparison.Ordinal)), Stop));
        Assert.Equal(1, probe.CompletionCalls);
    }

    [Fact]
    public async Task EncodedSnippetRoundTripsWithItsEditableStop()
    {
        var probe = new Probe { Insert = "`${literal}\\\ntext" };
        var host = JavaScriptLanguage.Create("sql", new(probe, probe));
        var (doc, req, items) = await Suggest("const q = sql`a|bc`;", host);
        using var view = new EditorSession(doc);
        view.MoveTo(doc.Snapshot.GetPoint(req.Offset));
        var item = Assert.Single(items);
        Assert.True(req.TryApply(view, item));
        Assert.Equal("text", view.SelectedText);
        var result = await host.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal(probe.Insert, probe.Seen);
        Assert.Single(result.Languages);
        view.Undo();
        Assert.Equal(req.Snapshot.GetText(), doc.GetText());
    }

    [Theory]
    [InlineData("const q = sql`a\\n\\x41\\u0042\\u{1f319}\\`\\\\z`;", "a\nAB\ud83c\udf19`\\z")]
    [InlineData("const q = sql`A\r\nB\\\r\nC`;", "A\nBC")]
    [InlineData("const q = sql`${a}${b}`;", "??")]
    [InlineData("const q = sql`\\${notAnExpression}`;", "${notAnExpression}")]
    public async Task ProviderReceivesExactlyTheCookedLiteral(string source, string expected)
    {
        var probe = new Probe();
        var adapter = JavaScriptLanguage.Create("sql", new(probe));
        await adapter.Analyzer!.AnalyzeAsync(new EditorDocument(source).Snapshot, Stop);
        Assert.Equal(expected, probe.Seen);
    }

    [Fact]
    public async Task ContinuationSplitsReadOnlyDecorationsButDoesNotAllowAnEditAcrossIt()
    {
        const string text = "sql`abc\\\r\n\\\ndef`";
        var probe = new Probe();
        var adapter = JavaScriptLanguage.Create("sql", new(probe));
        var result = await adapter.Analyzer!.AnalyzeAsync(new EditorDocument(text).Snapshot, Stop);
        Assert.Equal("abcdef", probe.Seen);
        Assert.Equal(["abc", "def"], result.Tokens.Where(t => t.Hover == "child")
            .Select(t => text[t.Span.Start..t.Span.End]));
        Assert.Null(Assert.Single(result.Diagnostics).Fix);
    }

    [Fact]
    public async Task BadEscapeProducesNoticeAndNoEditableProjection()
    {
        var source = new EditorDocument("const q = sql`\\8`;").Snapshot;
        var result = await JavaScript().Analyzer!.AnalyzeAsync(source, Stop);
        Assert.Equal("js.template", Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.Languages);
    }

    [Fact]
    public async Task BatchCannotBreakOutOfATemplateByJoiningOldCharacters()
    {
        var host = JavaScriptLanguage.Create("sql", new EditorLanguage(new JoinDollarAndBrace()));
        var source = new EditorDocument("sql`$xx{value}`").Snapshot;
        var result = await host.Analyzer!.AnalyzeAsync(source, Stop);
        Assert.Null(Assert.Single(result.Diagnostics).Fix);
    }

    private sealed class JoinDollarAndBrace : ILanguageAnalyzer
    {
        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token) =>
            new(new LanguageAnalysis
            {
                Diagnostics = [new Diagnostic(new(0, 1), "Join")
                {
                    Fix = new QuickFix("Join", snapshot,
                        new TextEdit(new(0, 1), new(0, 2), ""), new TextEdit(new(0, 2), new(0, 3), ""))
                }]
            });
    }

    private sealed class Probe : ILanguageAnalyzer, ICompletionProvider
    {
        public string? Seen { get; private set; }
        public int CompletionCalls { get; private set; }
        public string? Insert { get; init; }

        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
        {
            Seen = snapshot.GetText();
            var range = new TextSpan(0, snapshot.Length);
            return new(new LanguageAnalysis
            {
                Tokens = [new(range, TokenKind.String, "child")],
                Diagnostics = [new Diagnostic(range, "Check")
                {
                    Fix = new QuickFix("Change", snapshot, new TextEdit(default, snapshot.End, "x"))
                }]
            });
        }

        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        {
            CompletionCalls++;
            var value = Insert ?? "no";
            return new(ImmutableArray.Create(new CompletionItem("apply", new(0, request.Snapshot.Length), value,
                Placeholder: Insert is null ? null : new TextSpan(value.Length - 4, 4))));
        }
    }
}
