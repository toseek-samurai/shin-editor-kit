using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Json;
using EditorKit.Sql;
using EditorKit.Web;

namespace EditorKit.Workspace.Tests;

public sealed class DocumentContextTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Outline_keeps_sql_fragments_separate_from_javascript_interpolations()
    {
        var sql = SqlLanguage.Create(new Dictionary<string, string[]> { ["products"] = ["price"] });
        var web = new WebLanguages(JavaScriptLanguage.Create("sql", sql));
        const string html = "<!-- \U0001F310 -->\r\n<script>\r\nconst limit = 8;\r\nconst q = sql\u0060SELECT p.price FROM products p " +
            "WHERE p.price > \u0024{limit} ORDER BY p.price\u0060;\r\n</script>";
        var text = new EditorDocument(html).Snapshot;
        var report = await web.Html.Analyzer!.AnalyzeAsync(text, Token);
        var map = DocumentOutline.Create(text, report, "HTML", token: Token);
        string[] At(string label) => map.PathAt(html.IndexOf(label, StringComparison.Ordinal) + 1).Select(s => s.Name).ToArray();
        Assert.Contains("SELECT", At("p.price"));
        Assert.Contains("sql", At("WHERE"));
        int hole = html.IndexOf("limit}", StringComparison.Ordinal) + 1;
        Assert.Equal("javascript", report.LanguageAt(hole));
        Assert.DoesNotContain("sql", At("limit}"));
        Assert.Contains("q", At("limit}"));
        Assert.Contains("javascript", At("limit}"));
        Assert.Contains("ORDER", At("ORDER"));
        Assert.All(map.Entries("doc"), h => Assert.True(h.Span!.Value.Fits(text.Length)));
        Assert.Contains(map.Entries("doc"), hit => hit.Depth >= 2);
    }

    [Fact]
    public async Task Event_handlers_and_custom_mime_types_require_explicit_host_bindings()
    {
        const string html = "<button onclick=\"if (a &amp;&amp; b) return true;\" data-note=\"return 1;\">Test</button>" +
            "<script type='application/x-settings; charset=utf-8'>{\"theme\":\"dark\"}</script><script type='unknown'>nope</script>";
        var text = new EditorDocument(html).Snapshot;
        var js = JavaScriptLanguage.Create("data", JsonLanguage.Create());
        var plain = new WebLanguages(js);
        var configured = new WebLanguages(js, eventHandlers: JavaScriptLanguage.CreateFunctionBody(new([])),
            scriptTypes: new Dictionary<string, (string, EditorLanguage)> { ["application/x-settings"] = ("json", JsonLanguage.Create()) });
        int At(string snippet) => html.IndexOf(snippet, StringComparison.Ordinal);
        var off = await plain.Html.Analyzer!.AnalyzeAsync(text, Token);
        Assert.Null(off.LanguageAt(At("return true")));
        Assert.Null(off.LanguageAt(At("theme")));
        var on = await configured.Html.Analyzer!.AnalyzeAsync(text, Token);
        Assert.Equal("javascript", on.LanguageAt(At("return true")));
        Assert.Contains(on.Tokens, t => t.Span.Start == At("return true") && t.Kind == TokenKind.Keyword);
        Assert.Equal("json", on.LanguageAt(At("theme")));
        Assert.Null(on.LanguageAt(At("return 1")));
        Assert.Null(on.LanguageAt(At("nope")));
        Assert.Empty(on.Diagnostics);
    }

    [Fact]
    public void Nested_symbols_use_extent_for_breadcrumbs_but_select_only_names()
    {
        var doc = new EditorDocument("function f() { return value; }");
        var outer = new DocumentSymbol("f", "function", new(9, 1), new(0, doc.Length));
        var field = new DocumentSymbol("value", "const", new(22, 5), new(22, 5));
        var invalid = new DocumentSymbol("stale", "method", new(80, 9), new(79, 40));
        var map = DocumentOutline.Create(doc.Snapshot, new(), "TS", [field, outer, invalid], Token);
        Assert.Equal(["f","value"], map.PathAt(24).Select(s => s.Name));
        Assert.Equal(["f"], map.PathAt(28).Select(s => s.Name));
        Assert.Equal(2, map.Items.Length);
        Assert.Equal(field.Selection, map.Entries("doc")[1].Span);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => DocumentOutline.Create(doc.Snapshot, new(), "TS", token: stop.Token));
    }

    [Fact]
    public void Problems_deduplicate_host_and_provider_but_expire_on_context_and_text_changes()
    {
        var doc = new EditorDocument("body");
        var language = new EditorLanguage();
        var diagnostics = new ProjectDiagnostics();
        var first = doc.Snapshot;
        var row = new Diagnostic(new(0, 1), "BFF: Invalid value") { Code = "bff" };
        diagnostics.Remember(first, language, new() { Diagnostics = [row] });
        var file = new ProjectFile("a", "alpha", first, language);
        var same = file with { Issues = [new("Invalid value", DiagnosticSeverity.Error, new(0, 1))] };
        Assert.Single(diagnostics.Collect([same]));
        Assert.Empty(diagnostics.Collect([file with { Language = new() }]));
        Assert.Empty(diagnostics.Collect([]));
        var unlocated = new ProjectIssue("Contract not loaded", DiagnosticSeverity.Information, null);
        var hits = diagnostics.Collect([file with { Issues = [unlocated] }]);
        Assert.Equal(2, hits.Length);
        Assert.Null(hits[1].Span);
        doc.Replace(default, doc.End, "edited");
        Assert.Empty(diagnostics.Collect([file with { Text = doc.Snapshot }]));
    }

    [Fact]
    public async Task Sql_outline_uses_token_kinds_not_words_in_literals_or_comments()
    {
        var sql = SqlLanguage.Create(new Dictionary<string, string[]> { ["products"] = ["price"] });
        var text = new EditorDocument("SELECT 'WHERE' AS note, p.price FROM products p -- JOIN\r\nWHERE p.price > 0").Snapshot;
        var report = await sql.Analyzer!.AnalyzeAsync(text, Token);
        var map = DocumentOutline.Create(text, report, "SQL", token: Token);
        Assert.Equal(["SELECT", "FROM", "WHERE"], map.Items.Where(s => s.Kind == "clause").Select(s => s.Name));
        Assert.Contains(map.Items, s => s.Kind == "source");
    }
}
