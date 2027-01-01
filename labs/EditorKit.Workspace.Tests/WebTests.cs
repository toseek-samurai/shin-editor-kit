using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Sql;
using EditorKit.Web;

namespace EditorKit.Workspace.Tests;

public sealed class WebTests
{
    private static readonly WebLanguages Web = new(JavaScriptLanguage.Create("sql",
        SqlLanguage.Create(new Dictionary<string, string[]> { ["products"] = ["price", "title"] })));

    [Fact]
    public async Task NestedLanguagesShareTheOriginalUtf16BufferAndUndo()
    {
        const string html = "<!-- \U0001F30D -->\r\n<style>.sale { col }</style>\r\n" +
            "<script type='module'>const max = 3; const rows = sql`select p. from products p limit ${max}`;</script>" +
            "<script type='application/json'>{\"mode\": true}</script>";
        var token = TestContext.Current.CancellationToken;
        var doc = new EditorDocument(html);
        int At(string value) => html.IndexOf(value, StringComparison.Ordinal);
        var result = await Web.Html.Analyzer!.AnalyzeAsync(doc.Snapshot, token);
        Assert.Equal("css", result.LanguageAt(At(".sale")));
        Assert.Equal("javascript", result.LanguageAt(At("const")));
        Assert.Equal("sql", result.LanguageAt(At("select")));
        Assert.Equal("javascript", result.LanguageAt(At("max}")));
        Assert.Equal("json", result.LanguageAt(At("mode")));
        Assert.Null(result.LanguageAt(At("</style>") + 1));
        Assert.All(result.Tokens, t => Assert.True(t.Span.Fits(html.Length)));
        for (int i = 1; i < result.Tokens.Length; i++)
            Assert.True(result.Tokens[i - 1].Span.End <= result.Tokens[i].Span.Start);
        using var view = new EditorSession(doc);
        foreach (var (at, label) in new[] { (At("col }") + 3, "color"), (At("p. ") + 2, "price") })
        {
            view.MoveTo(doc.Snapshot.GetPoint(at));
            var request = new CompletionRequest(doc.Snapshot, at) { IsExplicit = true };
            var matches = await Web.Html.Completion!.CompleteAsync(request, token);
            var chosen = Assert.Single(matches, item => item.Label == label);
            Assert.True(request.TryApply(view, chosen));
            Assert.Contains(label, doc.GetText());
            doc.Undo();
            Assert.Equal(html, doc.GetText());
        }
    }

    [Theory]
    [InlineData("<script>const value = 3;", "value", "javascript")]
    [InlineData("<style>", "", "css")]
    [InlineData("<style data-note='>'>.note {}", "note {}", "css")]
    [InlineData("<script type='unfinished", "unfinished", null)]
    [InlineData("<style/>hello", "hello", null)]
    [InlineData("<script></script>", "</script>", "javascript")]
    [InlineData("<script type='text/plain'>hello</script>", "hello", null)]
    [InlineData("<div style=\"content:&quot;test&quot;; color:red\">", "color", "css")]
    [InlineData("<!-- <script>x</script> -->", "x", null)]
    public async Task ToleratePartialAndInertMarkup(string html, string needle, string? expected)
    {
        var doc = new EditorDocument(html);
        var result = await Web.Html.Analyzer!.AnalyzeAsync(doc.Snapshot, TestContext.Current.CancellationToken);
        int at = needle == "" ? html.Length : html.IndexOf(needle, StringComparison.Ordinal);
        Assert.Equal(expected, result.LanguageAt(at));
    }

    private sealed class BreakOut : ICompletionProvider
    {
        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
            => new(ImmutableArray.Create(new CompletionItem("unsafe", new(request.Offset, 0), "ript>")));
    }

    [Fact]
    public async Task RejectClosingTagsFormedAcrossTheInsertionBoundary()
    {
        var language = new WebLanguages(new(null, new BreakOut())).Html;
        const string text = "<script>/* </Sc */</script>";
        var request = new CompletionRequest(new EditorDocument(text).Snapshot, text.IndexOf(" */", StringComparison.Ordinal));
        Assert.Empty(await language.Completion!.CompleteAsync(request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NavigateAndPreviewOnlyAuthorizedStaticSelectorsAndRejectStaleBatches()
    {
        using var project = new EditorWorkspace();
        var token = TestContext.Current.CancellationToken;
        WorkspaceDocument Open(string kind, string path, string text, string scope = "page")
        {
            var uri = new Uri("view://project/" + path);
            var doc = project.Open(uri, new(text), _ => project.Symbols.Attach(uri, Web.Html, WebSymbols.IsSimpleName));
            Assert.True(doc.TryIndex(doc.Capture(), WebSymbols.Collect(scope, kind, doc.Buffer.Snapshot, token)));
            return doc;
        }
        var html = Open("html", "page.html", "<main class='sale extra' id='hero'>sale</main>");
        var css = Open("css", "page.css", ".sale { color: #fff; content: '.sale' } .extra {}");
        var js = Open("javascript", "page.js", "document.querySelector('.sale'); document.querySelector('.' + 'sale');");
        Open("css", "other.css", ".sale {}", "different");
        int at = html.Buffer.GetText().IndexOf("sale", StringComparison.Ordinal);
        var basis = html.Buffer.Snapshot;
        var found = await html.Language.Navigation!.GetTargetsAsync(basis, at, token);
        Assert.Equal(css.Uri, found!.ExternalDefinition!.Uri);
        Assert.True(project.IsCurrent(found.ExternalDefinition));
        Assert.Equal(js.Uri, Assert.Single(found.ExternalReferences).Uri);
        var rename = html.Language.Rename!;
        Assert.Null(await rename.PreviewRenameAsync(basis, at, "extra", token));
        Assert.Null(await rename.PreviewRenameAsync(basis, at, "invalid name", token));
        var preview = await rename.PreviewRenameAsync(basis, at, "offer", token);
        Assert.Equal(3, preview!.Documents.Length);
        Assert.All(preview.Documents, d => Assert.Single(d.Edits));
        Assert.True(project.Symbols.IsCurrent(preview));
        Assert.Same(basis, html.Buffer.Snapshot);
        css.Buffer.Replace(css.Buffer.End, css.Buffer.End, " ");
        Assert.False(project.Symbols.IsCurrent(preview));
        Assert.False(project.IsCurrent(found.ExternalDefinition));
        Open("css", "one.css", ".sale {}");
        Open("css", "two.css", ".sale {}");
        Assert.Null(await rename.PreviewRenameAsync(basis, at, "offer", token));
    }
}
