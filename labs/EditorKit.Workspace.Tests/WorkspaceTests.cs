using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Json;
using EditorKit.Web;

namespace EditorKit.Workspace.Tests;

public sealed class WorkspaceTests
{
    private static readonly Uri Caller = new("query://contracts/caller.ts");
    private static readonly ContextKey<string> Export = new("invoice.output");

    [Fact]
    public async Task ReplacementAndUndoInvalidateOnlyConsumersIncludingPreviouslyMissingExports()
    {
        using var workspace = new EditorWorkspace();
        using var compiler = new TypeScriptLanguageService(() => TypeScriptRuntime.CreateProvider());
        var contract = new EditorDocument("""{"type":"object","additionalProperties":false,"properties":{"name":{"type":"string"}},"required":["name"]}""");
        var model = workspace.Open(new("query://contracts/invoice.json"), contract, _ => JsonLanguage.Create());
        var buffer = new EditorDocument("return input.name;");
        var caller = workspace.Open(Caller, buffer, facts =>
        {
            if (facts.Get(Export) is not { } schema) return new();
            using var parsed = JsonDocument.Parse(schema);
            return compiler.CreateFunctionBody(new([new("input", "Invoice") { Required = true }]),
                new() { Schemas = new Dictionary<string, JsonElement> { ["Invoice"] = parsed.RootElement } });
        });
        int changed = 0;
        caller.LanguageChanged += _ => changed++;
        var initial = caller.Capture();
        var peer = model.Capture();
        void Publish() => workspace.Publish(Export, contract.GetText());
        Publish();
        Assert.False(initial.IsCurrent(caller));
        Assert.True(peer.IsCurrent(model));
        var saved = caller.Capture();
        var token = TestContext.Current.CancellationToken;
        Assert.Empty((await saved.Language.Analyzer!.AnalyzeAsync(saved.Snapshot, token)).Diagnostics);
        Publish();
        Assert.True(saved.IsCurrent(caller));
        contract.Changed += _ => Publish();
        contract.Replace(new(0, 0), contract.End, contract.GetText().Replace("name", "note"));
        Assert.False(saved.IsCurrent(caller));
        Assert.True(saved.Token.IsCancellationRequested);
        var next = caller.Capture();
        var result = await next.Language.Analyzer!.AnalyzeAsync(next.Snapshot, token);
        Assert.Contains(result.Diagnostics, issue => issue.Code == "TS2339");
        var items = await next.Language.Completion!.CompleteAsync(new(next.Snapshot, "return input.".Length), token);
        Assert.Contains(items, i => i.Label == "note");
        Assert.DoesNotContain(items, i => i.Label == "name");
        contract.Undo();
        Assert.Empty((await caller.Language.Analyzer!.AnalyzeAsync(buffer.Snapshot, token)).Diagnostics);
        Assert.Same(saved.Snapshot, buffer.Snapshot);
        Assert.False(buffer.IsModified);
        Assert.Equal(3, changed);
        workspace.Publish(Export, null);
        Assert.Null(caller.Language.Analyzer);
    }

    [Fact]
    public void RevokeAndCloseRejectStaleResultsEvenWhenTheBufferOrLanguageIsReused()
    {
        using var w = new EditorWorkspace();
        var buffer = new EditorDocument("abc");
        var language = new EditorLanguage();
        var doc = w.Open(Caller, buffer, facts => { facts.Get(Export); return language; });
        var before = doc.Capture();
        w.Publish(Export, "version");
        Assert.False(before.IsCurrent(doc));
        Assert.False(doc.TryIndex(before, []));
        var live = doc.Capture();
        w.Close(Caller);
        var reopened = w.Open(Caller, buffer, _ => language);
        Assert.False(live.IsCurrent(reopened));
        Assert.Throws<ObjectDisposedException>(() => doc.Capture());
        var request = reopened.Capture();
        buffer.Replace(buffer.End, buffer.End, "d");
        Assert.False(request.IsCurrent(reopened));
        w.Dispose();
        Assert.Null(w.Find(Caller));
        Assert.Throws<ObjectDisposedException>(() => w.Publish(Export, "new"));
    }

    [Fact]
    public void DependencySetFollowsTheCurrentBranchAndFailureDetachesOldServices()
    {
        using var w = new EditorWorkspace();
        var switchKey = new ContextKey<string>("active");
        var other = new ContextKey<string>("other");
        var bound = w.Open(Caller, new(), c =>
        {
            var shape = c.Get(c.Get(switchKey) == null ? other : Export);
            if (shape == "bad") throw new FormatException();
            return JsonLanguage.Create();
        });
        var old = bound.Capture();
        w.Publish(Export, "ignored");
        Assert.True(old.IsCurrent(bound));
        w.Publish(switchKey, "use export");
        var current = bound.Capture();
        w.Publish(other, "ignored");
        Assert.True(current.IsCurrent(bound));
        Assert.Throws<AggregateException>(() => w.Publish(Export, "bad"));
        Assert.False(current.IsCurrent(bound));
        Assert.Null(bound.Language.Analyzer);
        w.Publish(Export, "fixed");
        Assert.NotNull(bound.Language.Analyzer);
    }
}
