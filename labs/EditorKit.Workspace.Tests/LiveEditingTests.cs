using EditorKit.Core;
using EditorKit.Grammars;
using EditorKit.JavaScript;
using EditorKit.Json;
using EditorKit.Web;

namespace EditorKit.Workspace.Tests;

public sealed class LiveEditingTests
{
    [Fact]
    public async Task AllTypingPrefixesKeepValidHostCoordinates()
    {
        var token = TestContext.Current.CancellationToken;
        var html = new WebLanguages(JavaScriptLanguage.Create("config", JsonLanguage.Create())).Html;
        const string sample = "<main class=\"test\">\r\n<style>.test{color:red}</style>" +
            "<script type='module'>const data = config`{\"qty\":1}`;</script>" +
            "<div style=\"content:&quot;ok&quot;;\"></div></main>";
        var editor = new EditorDocument();
        foreach (char c in sample)
        {
            editor.Replace(editor.End, editor.End, c.ToString());
            var snapshot = editor.Snapshot;
            var report = await html.Analyzer!.AnalyzeAsync(snapshot, token);
            Assert.All(report.Tokens, t => Assert.True(t.Span.Fits(snapshot.Length)));
            Assert.All(report.Languages, t => Assert.True(t.Span.Fits(snapshot.Length)));
            Assert.All(report.Diagnostics, t => Assert.True(t.Span.Fits(snapshot.Length)));
            var items = await html.Completion!.CompleteAsync(new(snapshot, snapshot.Length), token);
            Assert.All(items, t => Assert.True(t.Replacement.Fits(snapshot.Length)));
        }
    }

    [Fact]
    public void OneChangedExportDoesNotRebindTheOtherNinetyNineDocuments()
    {
        using var project = new EditorWorkspace();
        var calls = new int[100];
        var documents = Enumerable.Range(0, calls.Length).Select(i =>
            project.Open(new Uri($"query://dev/{i}"), new(), facts =>
            {
                calls[i]++;
                facts.Get(new ContextKey<string>($"contract/{i}"));
                return new();
            })).ToArray();
        var requests = documents.Select(d => d.Capture()).ToArray();
        for (int i = 0; i < 100; i++) project.Publish(new ContextKey<string>("contract/42"), i.ToString());
        for (int i = 0; i < calls.Length; i++)
        {
            Assert.Equal(i == 42 ? 101 : 1, calls[i]);
            Assert.Equal(i != 42, requests[i].IsCurrent(documents[i]));
        }
    }

    [Fact]
    public async Task LateIndexCannotCrossScopeOrReopen()
    {
        using var dev = new EditorWorkspace();
        using var stage = new EditorWorkspace();
        var uri = new Uri("module://lib/orders");
        var plain = new EditorLanguage();
        var source = new EditorDocument("hello");
        var doc = dev.Open(uri, source, _ => plain);
        var request = doc.Capture();
        var outside = stage.Open(uri, EditorDocument.ReadOnly(source.Snapshot), _ => plain);
        Assert.False(outside.TryIndex(request, []));
        var pending = new TaskCompletionSource<SymbolOccurrence[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> ReadAsync() => doc.TryIndex(request, await pending.Task);
        var late = ReadAsync();
        dev.Close(uri);
        var replacement = dev.Open(uri, source, _ => plain);
        pending.SetResult([new(new("app", "method", "hello"), new(0, 5), true)]);
        Assert.False(await late);
        Assert.False(request.IsCurrent(replacement));
    }

    [Fact]
    public void RegistryUsesExplicitIdentityBeforeExtensionAndNeverLoadsOtherLanguages()
    {
        var registry = new LanguageRegistry();
        int started = 0;
        registry.Register("external", _ => { started++; return new(); }, ".cpp");
        var json = JsonLanguage.Create();
        registry.Register("json", _ => json, ".json");
        var uri = new Uri("draft://preview/item.cpp");
        using var w = new EditorWorkspace();
        var doc = w.Open(uri, new(), registry.Resolve(uri, "JSON"));
        Assert.Same(json, doc.Language);
        Assert.Equal(0, started);
        Assert.Throws<ArgumentException>(() => registry.Register("other", _ => json, ".CPP"));
        Assert.Throws<NotSupportedException>(() => registry.Resolve(uri, "unknown"));
    }

    [Fact]
    public async Task ReadOnlyReferencesAllowNavigationButNotPartialRename()
    {
        using var project = new EditorWorkspace();
        var token = TestContext.Current.CancellationToken;
        var file = new Uri("app://page/style.css");
        var other = new Uri("app://page/content.html");
        var css = project.Open(file, new(".sale {}"), _ => project.Symbols.Attach(file, new(), WebSymbols.IsSimpleName));
        var symbol = new SymbolId("page", "class", "sale");
        Assert.True(css.TryIndex(css.Capture(), [new(symbol, new(1, 4), true)]));
        var rename = css.Language.Rename!;
        var snapshot = css.Buffer.Snapshot;
        var before = await rename.PreviewRenameAsync(snapshot, 2, "offer", token);
        Assert.True(project.Symbols.IsCurrent(before!));
        var pinned = project.Open(other, EditorDocument.ReadOnly(new EditorDocument("sale").Snapshot), _ => new());
        Assert.True(pinned.TryIndex(pinned.Capture(), [new(symbol, new(0, 4), false)]));
        Assert.False(project.Symbols.IsCurrent(before!));
        var found = await css.Language.Navigation!.GetTargetsAsync(snapshot, 2, token);
        Assert.Equal(other, Assert.Single(found!.ExternalReferences).Uri);
        Assert.Null(await rename.PreviewRenameAsync(snapshot, 2, "offer", token));
        project.Close(other);
        var after = await rename.PreviewRenameAsync(snapshot, 2, "offer", token);
        Assert.True(project.Symbols.IsCurrent(after!));
        project.Close(file);
        Assert.False(project.Symbols.IsCurrent(after!));
    }

    [Fact]
    public async Task UnknownExtensionIsNotReportedAsSuccess()
    {
        var language = new GrammarCatalog().ForExtension(".missing-test-42");
        var result = await language.Analyzer!.AnalyzeAsync(new EditorDocument("test").Snapshot, TestContext.Current.CancellationToken);
        Assert.False(result.HasDiagnosticReport);
        Assert.Equal("grammar.unavailable", Assert.Single(result.Diagnostics).Code);
    }
}
