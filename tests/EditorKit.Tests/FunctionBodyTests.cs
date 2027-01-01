using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed class FunctionBodyTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private static readonly JavaScriptFunction Load = new("portal.orders.load", "Order[]",
        [new("filter", [new("shop", "object"), new("shop.id", "number") { Required = true },
            new("limit", "number")], InitialValue: "request"),
         new("settings", [new("deadline", "number")], Optional: true)],
        [new("rows", "array"), new("rows[].caption", "string"), new("stats", "object"), new("stats.total", "number")],
        IsAsync: true);

    private static readonly JavaScriptContext Base = new(
        [new("env.region.code", "string"), new("env.labels", "string") { Key = "a.b-key" }],
        [Load, new("utils.read", "Summary", [], [new("name", "string")])]);
    private static readonly JavaScriptContext Local = new(
        [new("request.user.email", "string"), new("request.orders[].price", "number")], parent: Base);

    private static async Task<CompletionItem[]> Complete(string text, JavaScriptContext? context = null)
    {
        var lang = JavaScriptLanguage.CreateFunctionBody(context ?? Local);
        var snapshot = new EditorDocument(text).Snapshot;
        return [.. await lang.Completion!.CompleteAsync(new(snapshot, text.Length), Stop)];
    }

    [Theory]
    [InlineData("return env.region?.", "code")]
    [InlineData("const {region: r} = env; r.", "code")]
    [InlineData("const {orders: rows} = request; rows[0].", "price")]
    [InlineData("const user = request.user; user.", "email")]
    [InlineData("const order = request.orders?.[0]; order.", "price")]
    [InlineData("return await portal.orders.", "load")]
    [InlineData("const page = await portal.orders.load(request); page.stats.", "total")]
    [InlineData("const {rows} = await portal.orders.load(request); rows[1].", "caption")]
    [InlineData("const [a,b] = await Promise.all([other,portal.orders.load(request)]); b.rows[0].", "caption")]
    [InlineData("return (await portal.orders.load(request)).stats.", "total")]
    [InlineData("return utils.read().", "name")]
    [InlineData("const r=env.region; { const r=request.user; } r.", "code")]
    [InlineData("await portal.orders.load({ shop: { ", "id")]
    [InlineData("await portal.orders.load({ limit: 1, ", "shop")]
    [InlineData("await portal.orders.load({ limit: 1 }, { ", "deadline")]
    [InlineData("await portal.orders.load({ shop: env.region.", "code")]
    public async Task ResolvesHostDeclarationsWithoutEvaluation(string source, string name)
        => Assert.Equal(name, Assert.Single(await Complete(source)).Label);

    [Theory]
    [InlineData("/* env.region.")]
    [InlineData("const text = 'portal.orders.")]
    [InlineData("const page = portal.orders.load(request); page.")]
    [InlineData("const x = request[key]; x.")]
    [InlineData("let x = request.user; x = {}; x.")]
    [InlineData("const env = {}; env.region.")]
    [InlineData("if (true) { const x = request.user; } x.")]
    [InlineData("const [a] = await Promise.all([...other]); a.")]
    [InlineData("const Promise = custom; const [a] = await Promise.all([portal.orders.load(request)]); a.")]
    [InlineData("{ const [request] = await custom.load(); request.")]
    [InlineData("const {a: {request = other}} = x; request.")]
    [InlineData("const [head, ...request] = list; request.")]
    [InlineData("const {[which]: request} = x; request.")]
    [InlineData("await portal.orders.load({ limit: 1, shop: {}, ")]
    [InlineData("await portal.orders.load({}, { deadline: 1, ")]
    public async Task DoesNotInventBindings(string source) => Assert.Empty(await Complete(source));

    [Fact]
    public async Task NestedObjectAliasesKeepTheirHostPath()
    {
        var context = new JavaScriptContext([new("env.user.contact.email", "string")]);
        var items = await Complete("const {user: {contact: person}} = env; person.", context);
        Assert.Equal("email", Assert.Single(items).Label);
    }

    [Fact]
    public async Task LiteralKeysAndCallsAreSingleUndoSteps()
    {
        Assert.Equal("await portal.orders.load(request)", Load.Invocation);
        foreach (var (text, expected) in new[] {
            ("return env.labels.", "return env.labels[\"a.b-key\"]"),
            ("return env.labels?.", "return env.labels?.[\"a.b-key\"]"),
            ("await portal.orders.lo", Load.Invocation) })
        {
            var document = new EditorDocument(text);
            using var session = new EditorSession(document);
            session.MoveTo(document.End);
            var item = Assert.Single(await Complete(text));
            Assert.True(new CompletionRequest(document.Snapshot, text.Length).TryApply(session, item));
            Assert.Equal(expected, document.GetText());
            session.Undo();
            Assert.Equal(text, document.GetText());
        }
    }

    [Fact]
    public async Task NavigationAndSignatureAreBoundToOneVocabulary()
    {
        const string text = "return await portal.orders.load(request)";
        var snapshot = new EditorDocument(text).Snapshot;
        Assert.Same(Load, Local.CallAt(snapshot, text.IndexOf("load", StringComparison.Ordinal), Stop));
        foreach (var line in new[] { "// " + text, "'portal.orders.load()'", "portal.orders[name]()", "other.load()" })
            Assert.Null(Local.CallAt(new EditorDocument(line).Snapshot, line.IndexOf("orders", StringComparison.Ordinal), Stop));
        Assert.Null(Local.CallAt(new EditorDocument("const portal = {}; " + text).Snapshot, 48, Stop));
        var prefix = new EditorDocument("await portal.orders.load({}, {").Snapshot;
        var language = JavaScriptLanguage.CreateFunctionBody(Local);
        var signature = await language.Signatures!.GetSignatureAsync(prefix, prefix.Length, Stop);
        Assert.Contains("limit?: number", signature!.Label);
        var span = signature.ActiveParameter!.Value;
        Assert.Equal("settings?", signature.Label.Substring(span.Start, span.Length));
        Assert.Empty(await Complete("request.user.", Base));
        var overlay = new JavaScriptContext([], [Load with { Results = [new("count", "number")] }], Base);
        const string source = "const reply = await portal.orders.load(); reply.";
        Assert.Equal("count", Assert.Single(await Complete(source, overlay)).Label);
        Assert.Equal(2, (await Complete(source, Base)).Length);
    }

    [Fact]
    public async Task HighlightingOnlyCannotOfferActionsOrDiagnostics()
    {
        var language = JavaScriptLanguage.CreateFunctionBody(Local);
        var valid = new EditorDocument("return await portal.orders.load(request)").Snapshot;
        Assert.Empty((await language.Analyzer!.AnalyzeAsync(valid, Stop)).Diagnostics);
        var broken = new EditorDocument("return env.region.").Snapshot;
        Assert.Single((await language.Analyzer.AnalyzeAsync(broken, Stop)).Diagnostics);
        var comparison = language.HighlightOnly();
        Assert.Null(comparison.Completion);
        Assert.Null(comparison.Signatures);
        var result = await comparison.Analyzer!.AnalyzeAsync(broken, Stop);
        Assert.NotEmpty(result.Tokens);
        Assert.Empty(result.Diagnostics);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await language.Completion!.CompleteAsync(new(valid, valid.Length), stopped.Token));
    }
}
