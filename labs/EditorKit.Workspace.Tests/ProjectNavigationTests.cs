using EditorKit.Core;
using EditorKit.TypeScriptProjects;

namespace EditorKit.Workspace.Tests;

public sealed class ProjectNavigationTests
{
    [Fact]
    public void History_is_bounded_and_replaces_forward_branch()
    {
        var trail = new ProjectHistory();
        for (int i = 0; i < 40; i++)
            trail.Record(new(i.ToString(), new(i, 3)));
        trail.Move(true, new("current", default));
        Assert.Equal("current", trail.Forward!.Value.Key);
        Assert.Equal(38, trail.Back!.Value.Caret.Line);
        trail.Move(false, new("39", new(39, 3)));
        for (int i = 39; i >= 8; --i)
        {
            Assert.Equal(i, trail.Back!.Value.Caret.Line);
            trail.Move(true, new("current", default));
        }
        Assert.Null(trail.Back);
        trail.Record(new("replacement", default));
        Assert.Null(trail.Forward);
        trail.Clear();
        Assert.Null(trail.Back);
    }

    [Fact]
    public void Ranking_preserves_keys_and_distinguishes_similarly_named_members()
    {
        ProjectHit[] hits = [new("a","Load","Libs"), new("b","Load","Models"),
            new("c","Loader","Libs"), new("d","LoadData","Methods")];
        Assert.Equal("b", Assert.Single(ProjectSearch.Filter(hits, "models ld")).Key);
        Assert.Equal(["a","b"], ProjectSearch.Filter(hits, "load", 2).Select(h => h.Key));
        Assert.Equal("d", Assert.Single(ProjectSearch.Filter(hits, "ldt")).Key);
        Assert.Empty(ProjectSearch.Filter(hits, "NoSuchSymbol"));
    }

    [Fact]
    public async Task Symbols_follow_the_virtual_project_and_references_preserve_exact_offsets()
    {
        using var project = new TypeScriptProject();
        var token = TestContext.Current.CancellationToken;
        var types = project.Open("model.ts", new("export interface Row { amount:number }"));
        var use = project.Open("use.ts", new("import type {Row} from './model';\r\nconst id = '\U0001F30A'; export const value=(row:Row)=>row.amount;"));
        var symbols = await project.SymbolsAsync(token);
        var field = Assert.Single(symbols, s => s.Name == "amount");
        Assert.Same(types.Buffer.Snapshot, field.Text);
        var spot = field.Text!.GetPoint(field.Span!.Value.Start);
        var refs = await ProjectSearch.SymbolsAsync(ProjectAction.References, field.Key, field.Name, types.Language, field.Text, spot, token);
        var usage = Assert.Single(refs, r => r.Key == use.Uri.AbsoluteUri);
        var point = use.Buffer.Snapshot.GetPoint(usage.Span!.Value.Start);
        var peek = Assert.Single(await ProjectSearch.SymbolsAsync(ProjectAction.Peek, usage.Key, "use.ts", use.Language,
            use.Buffer.Snapshot, point, token));
        Assert.Equal(field.Span, peek.Span);
        Assert.Same(types.Buffer.Snapshot, peek.Text);
        types.Buffer.Replace(default, types.Buffer.End, "export interface Row { total:number }");
        var updated = await project.SymbolsAsync(token);
        Assert.DoesNotContain(updated, s => s.Name == "amount");
        Assert.Contains(updated, s => s.Name == "total" && s.Text == types.Buffer.Snapshot);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => project.SymbolsAsync(cancelled.Token));
    }
}
