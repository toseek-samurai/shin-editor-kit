using EditorKit.Core;
using EditorKit.TypeScriptProjects;

namespace EditorKit.Workspace.Tests;

public sealed class TypeScriptProjectTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Task<LanguageAnalysis> Check(WorkspaceDocument doc) =>
        doc.Language.Analyzer!.AnalyzeAsync(doc.Buffer.Snapshot, Token).AsTask();

    [Fact]
    public async Task Invalid_settings_do_not_claim_a_working_compiler()
    {
        using var project = new TypeScriptProject(new TypeScriptSettings(new Dictionary<string, string>
        {
            ["tsconfig.json"] = "{"
        }));
        Assert.False(await project.IsReadyAsync(Token));
    }

    [Theory]
    [InlineData("@store/pricing", """{"paths":{"@store/*":["./src/*"]}}""")]
    [InlineData("pricing", """{"baseUrl":"./src"}""")]
    [InlineData("store", """{"paths":{"store":["./src/pricing.ts"]}}""")]
    public async Task VirtualAliasesAgreeAcrossNavigationAndNativeDiagnostics(string alias, string options)
    {
        using var project = new TypeScriptProject(new TypeScriptSettings(new Dictionary<string, string>
        {
            ["tsconfig.json"] = """{ "extends":"./tsconfig.shared", }""",
            ["tsconfig.shared.json"] = "{ \"compilerOptions\":" + options + " }"
        }));
        var price = project.Open("src/pricing.ts", new("export const price = (n:number) => n;"));
        var body = $"import {{price}} from '{alias}'; price('bad');";
        var caller = project.Open("app.ts", new(body));
        var deps = await project.DependenciesAsync(Token);
        Assert.NotNull(deps);
        Assert.Equal(price.Uri, Assert.Single(deps.Imports).Target);
        var jump = await caller.Language.Navigation!.GetTargetsAsync(caller.Buffer.Snapshot,
            body.LastIndexOf("price", StringComparison.Ordinal) + 1, Token);
        Assert.Equal(price.Uri, jump?.ExternalDefinition?.Uri);
        Assert.Equal("TS2345", Assert.Single((await Check(caller)).Diagnostics).Code);
    }

    [Fact]
    public async Task ImportReExportTypeAndEditUseTheCurrentVirtualFiles()
    {
        using var p = new TypeScriptProject();
        var types = p.Open("lib/types.ts", new("export interface Product { price: number }"));
        var barrel = p.Open("lib/index.ts", new("export type {Product} from './types';"));
        const string body = "import type {Product} from './lib';\r\nconst label = '\U0001F30D';\r\nexport const price = (p:Product) => p.price;";
        var file = p.Open("app.ts", new(body));
        var unrelated = p.Open("other.ts", new("export const x = 1;"));
        var view = (await p.DependenciesAsync(Token))!;
        Assert.NotNull(view);
        Assert.Equal(2, view.Imports.Length);
        Assert.Contains(barrel.Uri, view.Graph[file.Uri]);
        Assert.Equal(2, view.Graph.Distances(types.Uri, true)[file.Uri]);
        Assert.Empty((await Check(file)).Diagnostics);
        var before = file.Capture();
        var untouched = unrelated.Capture();
        var at = body.LastIndexOf("price", StringComparison.Ordinal);
        var found = await file.Language.Navigation!.GetTargetsAsync(file.Buffer.Snapshot, at + 1, Token);
        Assert.Equal(types.Uri, found!.ExternalDefinition!.Uri);
        var plan = await file.Language.Rename!.PreviewRenameAsync(file.Buffer.Snapshot, at + 1, "amount", Token);
        Assert.Equal(2, plan!.Documents.Length);
        Assert.True(p.IsCurrent(plan));
        Assert.Same(before.Snapshot, file.Buffer.Snapshot);
        types.Buffer.Replace(default, types.Buffer.End, "export interface Product { total: number }");
        Assert.False(before.IsCurrent(file));
        Assert.True(untouched.IsCurrent(unrelated));
        Assert.False(p.IsCurrent(found.ExternalDefinition));
        Assert.False(p.IsCurrent(plan));
        var changed = await Check(file);
        Assert.Contains(changed.Diagnostics, i => i.Code == "TS2339" && i.Span.Start == at);
        var options = await file.Language.Completion!.CompleteAsync(new(file.Buffer.Snapshot, at), Token);
        Assert.Contains(options, item => item.Label == "total");
        Assert.DoesNotContain(options, item => item.Label == "price");
        types.Buffer.Undo();
        Assert.Empty((await Check(file)).Diagnostics);
        Assert.Same(before.Snapshot, file.Buffer.Snapshot);
    }

    [Fact]
    public async Task FunctionSignatureUsesImportsAndNeverReadsUnregisteredFiles()
    {
        using var p = new TypeScriptProject();
        var source = p.Open("lib.ts", new("export function price(n: number, tax: number) { return n * tax; }"));
        const string call = "import {price} from './lib'; export const cost = price(1, 0.3);";
        var doc = p.Open("invoice.ts", new(call));
        var help = await doc.Language.Signatures!.GetSignatureAsync(doc.Buffer.Snapshot, call.IndexOf("0.3", StringComparison.Ordinal), Token);
        Assert.Contains("tax: number", help!.Label);
        Assert.Empty((await Check(doc)).Diagnostics);
        source.Buffer.Replace(default, source.Buffer.End, "export function price(n: number, tax: string) { return n; }");
        Assert.Contains((await Check(doc)).Diagnostics, d => d.Code == "TS2345");
        var external = p.Open("unknown.ts", new("import {value} from 'not-provided'; export {value};"));
        Assert.Contains((await Check(external)).Diagnostics, d => d.Code == "TS2307");
    }

    [Fact]
    public async Task MissingDependenciesCanAppearAndDisappearWithoutTouchingTheCaller()
    {
        using var p = new TypeScriptProject();
        var file = p.Open("reader.ts", new("import { read } from './data.js'; export const item = read();"));
        Assert.Contains((await Check(file)).Diagnostics, d => d.Code == "TS2307");
        Assert.Null(Assert.Single((await p.DependenciesAsync(Token))!.Imports).Target);
        var other = p.Open("data.ts", new("export function read(){ return 1; }"));
        Assert.Empty((await Check(file)).Diagnostics);
        p.Close(other);
        Assert.Contains((await Check(file)).Diagnostics, d => d.Code == "TS2307");
        Assert.Throws<ArgumentException>(() => p.Open("../secret.ts", new()));
    }

    [Fact]
    public async Task OversizedOrCancelledAnalysisNeverPublishesAnEmptyGraph()
    {
        using var p = new TypeScriptProject();
        var doc = p.Open("large.ts", new(new string(' ', 160_001)));
        Assert.Null(await p.DependenciesAsync(Token));
        Assert.False((await Check(doc)).HasDiagnosticReport);
        doc.Buffer.Replace(default, doc.Buffer.End, "import './missing';");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.DependenciesAsync(new(true)));
        Assert.Null(p.Dependencies);
        Assert.Null(Assert.Single((await p.DependenciesAsync(Token))!.Imports).Target);
    }

    [Fact]
    public async Task CyclesAreBoundedAndUnrelatedProjectsNeverShareExports()
    {
        using var p = new TypeScriptProject();
        var a = p.Open("a.ts", new("import './b';"));
        var b = p.Open("b.ts", new("import './a';"));
        var g = (await p.DependenciesAsync(Token))!.Graph;
        Assert.True(g.IsCyclic(a.Uri));
        Assert.Equal(b.Uri, Assert.Single(g.Distances(a.Uri)).Key);
        using var other = new TypeScriptProject();
        other.Open("a.ts", new("import './b';"));
        Assert.Null(Assert.Single((await other.DependenciesAsync(Token))!.Imports).Target);
    }
}
