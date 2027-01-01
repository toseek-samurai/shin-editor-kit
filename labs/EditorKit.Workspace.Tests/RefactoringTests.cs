using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.TypeScriptProjects;

namespace EditorKit.Workspace.Tests;

public sealed class RefactoringTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Uri Left = new("test://app/a.ts"), Right = new("test://app/b.ts");

    private static RenameDocument Edit(Uri uri, EditorDocument document) =>
        new(uri, document.Snapshot, [new(default, new(0, 5), "amount")]);

    private static EditorWorkspace Pair(EditorDocument a, EditorDocument b)
    {
        var project = new EditorWorkspace();
        project.Open(Left, a, _ => new());
        project.Open(Right, b, _ => new());
        return project;
    }

    [Fact]
    public void Batch_prepares_every_part_before_publishing_and_links_history()
    {
        var a = new EditorDocument("price");
        var b = new EditorDocument("price");
        using var project = Pair(a, b);
        var plan = new RenamePreview([Edit(Left, a), Edit(Right, b)]);
        int published = 0;
        void Observe(TextChange change)
        {
            Assert.Equal(a.GetText(), b.GetText());
            Assert.Throws<InvalidOperationException>(() => b.Replace(default, b.End, "edit"));
            published++;
        }
        a.Changed += Observe;
        b.Changed += Observe;
        Assert.False(project.TryApplyRename(plan));
        Assert.True(project.TryApplyRename(plan, p => p == plan));
        Assert.Equal(2, published);
        Assert.Equal("amount", a.GetText());
        Assert.False(project.TryApplyRename(plan, _ => true));
        a.Undo();
        Assert.False(a.IsModified || b.IsModified);
        Assert.True(a.CanRedo && b.CanRedo);
        b.Redo();
        Assert.Equal("amount", a.GetText());
        Assert.Equal(6, published);
        a.Changed -= Observe;
        b.Changed -= Observe;
        b.Replace(default, default, "!");
        Assert.False(a.CanUndo);
        Assert.Null(a.Undo());
        Assert.Equal("!amount", b.GetText());
        b.Undo();
        a.Undo();
        Assert.Equal("price", b.GetText());
        b.Replace(default, default, "*");
        Assert.False(a.CanRedo);
        Assert.Null(a.Redo());
    }

    [Fact]
    public void Reject_stale_readonly_duplicate_and_malformed_edits_without_partial_changes()
    {
        var a = new EditorDocument("price");
        var b = new EditorDocument("price");
        using var project = Pair(a, b);
        var second = Edit(Right, b);
        bool Apply(RenameDocument entry) => project.TryApplyRename(new([Edit(Left, a), entry]), _ => true);
        Assert.False(Apply(second with { Edits = [.. second.Edits, .. second.Edits] }));
        Assert.False(Apply(second with { Edits = [new(default, new(10, 0), "abc")] }));
        Assert.False(Apply(Edit(Left, a)));
        b.Replace(default, default, "1");
        Assert.False(Apply(second));
        project.Close(Right);
        Assert.False(Apply(Edit(Right, b)));
        project.Open(Right, EditorDocument.ReadOnly(b.Snapshot), _ => new());
        Assert.False(Apply(Edit(Right, b)));
        Assert.Equal("price", a.GetText());
        Assert.False(a.CanUndo);
    }

    [Fact]
    public void Broken_observer_cannot_prevent_peer_delivery_and_closed_documents_are_not_replayed()
    {
        var a = new EditorDocument("price");
        var b = new EditorDocument("price");
        using var project = Pair(a, b);
        int observed = 0;
        a.Changed += _ => throw new InvalidOperationException("observer");
        b.Changed += _ => observed++;
        Assert.Throws<AggregateException>(() => project.TryApplyRename(new([Edit(Left, a), Edit(Right, b)]), _ => true));
        Assert.Equal(1, observed);
        Assert.Equal("amount", b.GetText());
        project.Close(Right);
        Assert.Null(a.Undo());
        b.Replace(default, b.End, "standalone");
        Assert.Equal(2, observed);
    }

    [Fact]
    public async Task TypeScript_rename_follows_imports_validates_current_project_and_undo()
    {
        using var project = new TypeScriptProject();
        var a = project.Open("a.ts", new("export interface Row { price: number; currency: string }"));
        var b = project.Open("b.ts", new("import type {Row} from './a'; export const cost = (p: Row) => p.price;"));
        var text = b.Buffer.Snapshot;
        int offset = text.GetText().LastIndexOf("price", StringComparison.Ordinal);
        var provider = b.Language.Rename!;
        Assert.Null(await provider.PreviewRenameAsync(text, offset, "currency", Token));
        var plan = await provider.PreviewRenameAsync(text, offset, "amount", Token);
        Assert.NotNull(plan);
        Assert.False(project.TryApplyRename(plan with { Documents = [plan.Documents[0]] }));
        Assert.True(project.TryApplyRename(plan));
        Assert.Contains("amount", a.Buffer.GetText());
        Assert.Contains("p.amount", b.Buffer.GetText());
        Assert.False(project.TryApplyRename(plan));
        b.Buffer.Undo();
        Assert.Contains("price", a.Buffer.GetText());
        Assert.Equal(text.GetText(), b.Buffer.GetText());
    }

    [Fact]
    public async Task Body_rename_preserves_contract_keys_and_rejects_generated_or_shadowed_names()
    {
        using var service = new TypeScriptLanguageService(() => TypeScriptRuntime.CreateProvider());
        var language = service.CreateFunctionBody(new([new("input.price", "number")]));
        const string source = "// \U0001F310 price\r\nconst price = input.price;\r\nconst cost = 3;\r\nreturn { price, label: 'price' };";
        var doc = new EditorDocument(source);
        int at = source.IndexOf("price =", StringComparison.Ordinal);
        var rename = language.Rename!;
        foreach (string name in new[] { "cost", "input", "class", "price", "1bad" })
            Assert.Null(await rename.PreviewRenameAsync(doc.Snapshot, at, name, Token));
        Assert.Null(await rename.PreviewRenameAsync(doc.Snapshot, source.IndexOf("input.", StringComparison.Ordinal), "value", Token));
        Assert.Null(await rename.PreviewRenameAsync(doc.Snapshot, source.IndexOf(".price", StringComparison.Ordinal)+1, "value", Token));
        var plan = await rename.PreviewRenameAsync(doc.Snapshot, at, "unitPrice", Token);
        var edits = Assert.Single(Assert.IsType<RenamePreview>(plan).Documents).Edits;
        Assert.Equal(2, edits.Length);
        doc.ApplyEdits(doc.Snapshot, edits.AsSpan());
        Assert.Equal("// \U0001F310 price\r\nconst unitPrice = input.price;\r\nconst cost = 3;\r\nreturn { price: unitPrice, label: 'price' };", doc.GetText());
        doc.Undo();
        Assert.Equal(source, doc.GetText());
    }

    [Fact]
    public async Task Extract_and_spelling_fixes_are_local_and_explicit()
    {
        using var service = new TypeScriptLanguageService(() => TypeScriptRuntime.CreateProvider());
        var language = service.CreateFunctionBody(new([new("input.price", "number") { Required = true }]));
        var doc = new EditorDocument("const factor = 3;\nreturn input.price * factor;");
        var before = doc.Snapshot;
        var at = doc.GetText().IndexOf("input.price", StringComparison.Ordinal);
        var actions = await language.CodeActions!.GetActionsAsync(before, new(at, "input.price * factor".Length), Token);
        Assert.Same(before, doc.Snapshot);
        Assert.Contains(actions, fix => fix.Title.Contains("constant", StringComparison.OrdinalIgnoreCase));
        var fix = actions.First(f => f.Title.Contains("constant", StringComparison.OrdinalIgnoreCase));
        Assert.True(fix.TryApply(doc));
        Assert.DoesNotContain("__editorBody", doc.GetText());
        Assert.Equal(1, doc.Version);
        Assert.Empty((await language.Analyzer!.AnalyzeAsync(doc.Snapshot, Token)).Diagnostics);
        doc.Undo();
        Assert.Equal(before.GetText(), doc.GetText());
        Assert.False(fix.TryApply(doc));
        var typo = new EditorDocument("return input.prcie;");
        var corrections = await language.CodeActions.GetActionsAsync(typo.Snapshot, new(14, 0), Token);
        Assert.True(Assert.Single(corrections).TryApply(typo));
        Assert.Equal("return input.price;", typo.GetText());
    }
}
