using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Sql;
using EditorKit.Web;

namespace EditorKit.Workspace.Tests;

public sealed class ActionProviderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed class Offers(params QuickFix[] fixes) : ICodeActionProvider
    {
        public ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range,
            CancellationToken cancellationToken) => new(ImmutableArray.CreateRange(fixes));
    }

    [Fact]
    public async Task Merges_providers_with_diagnostics_and_rejects_invalid_edits()
    {
        var doc = new EditorDocument("ab");
        var text = doc.Snapshot;
        TextEdit edit = new(default, new(0,1), "x");
        var diagnostic = new Diagnostic(new(0, 1), "Unknown") { Fix = new("From report", text, edit) };
        var language = new EditorLanguage { CodeActions = new CodeActionSources(
            new Offers(new QuickFix("Duplicate", text, edit), new("Overlap", text, edit, edit)),
            new Offers(new QuickFix("Stale", new EditorDocument("ab").Snapshot, edit),
                new("Invalid", text, new TextEdit(default, new(9,0), "!")),
                new("Second", text, edit with { Text = "y" }))) };
        var fixes = await CodeActionSources.CollectAsync(language, new() { Diagnostics = [diagnostic] }, text, default, Token);
        Assert.Equal(["From report", "Second"], fixes.Select(f => f.Title));
        Assert.False(fixes[0].TryApply(EditorDocument.ReadOnly(text)));
        Assert.True(fixes[1].TryApply(doc));
        Assert.Equal("yb", doc.GetText());
        Assert.False(fixes[0].TryApply(doc));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CodeActionSources.CollectAsync(language, null, doc.Snapshot, default, cancellation.Token));
    }

    [Fact]
    public async Task Real_sql_actions_cross_two_layers_but_never_an_interpolation()
    {
        var sql = SqlLanguage.Create(new Dictionary<string, string[]> { ["products"] = ["price"] });
        var web = new WebLanguages(JavaScriptLanguage.Create("sql", sql));
        const string original = "<script>const p = 1; const v = sql\u0060select 'where', x.price from products x " +
            "where x.price > \u0024{p} /* select */ order by x.price\u0060;</script>";
        var doc = new EditorDocument(original);
        var start = original.IndexOf("select", StringComparison.Ordinal);
        var hole = original.IndexOf("\u0024{p}", StringComparison.Ordinal);
        var actions = web.Html.CodeActions!;
        Assert.Empty(await actions.GetActionsAsync(doc.Snapshot, new(start, hole + 6 - start), Token));
        var proposals = await actions.GetActionsAsync(doc.Snapshot, new(start, hole - start), Token);
        var change = Assert.Single(proposals);
        Assert.Equal(3, change.Edits.Length);
        Assert.True(change.TryApply(doc));
        Assert.Equal(original.Replace("select 'where'", "SELECT 'where'").Replace(" from products", " FROM products")
            .Replace("where x.price", "WHERE x.price"), doc.GetText());
        doc.Undo();
        Assert.Equal(original, doc.GetText());
    }

    [Fact]
    public async Task Rename_waits_for_indexed_peers_and_invalidates_when_another_document_changes()
    {
        using var workspace = new EditorWorkspace();
        WorkspaceDocument Open(string name)
        {
            var uri = new Uri("view://example/" + name);
            return workspace.Open(uri, new EditorDocument("hero"), _ => workspace.Symbols.Attach(uri, new(), _ => true));
        }
        var css = Open("style.css");
        var html = Open("page.html");
        var key = new SymbolId("view", "class", "hero");
        Assert.True(css.TryIndex(css.Capture(), [new(key, new(0,4), true)]));
        var provider = css.Language.Rename!;
        Assert.Null(await provider.PreviewRenameAsync(css.Buffer.Snapshot, 2, "title", Token));
        Assert.True(html.TryIndex(html.Capture(), [new(key, new(0,4), false)]));
        var preview = await provider.PreviewRenameAsync(css.Buffer.Snapshot, 2, "title", Token);
        Assert.NotNull(preview);
        html.Buffer.Replace(default, default, "section ");
        Assert.False(workspace.TryApplyRename(preview));
        Assert.False(css.Buffer.CanUndo);
        Assert.Null(await provider.PreviewRenameAsync(css.Buffer.Snapshot, 2, "title", Token));
    }

    [Fact]
    public void Bounded_search_keeps_highest_ranked_late_matches_and_stable_ties()
    {
        var rows = Enumerable.Range(0, 5000).Select(i => new ProjectHit(i.ToString(), "all_" + i, "Libs"))
            .Append(new("x", "all", "Libs")).Append(new("y", "ALL", "Models"));
        Assert.Equal(["x","y","0","1","10"], ProjectSearch.Filter(rows, "all", 5).Select(h => h.Key));
        Assert.Equal(["0","1","2"], ProjectSearch.Filter(rows, "", 3).Select(h => h.Key));
    }
}
