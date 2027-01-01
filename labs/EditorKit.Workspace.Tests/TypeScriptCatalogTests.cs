using EditorKit.Core;
using EditorKit.Files;
using EditorKit.TypeScriptProjects;

namespace EditorKit.Workspace.Tests;

public sealed class TypeScriptCatalogTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("editor-catalog-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private void Write(string path, string text)
    {
        var filename = Path.Combine(root.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
        File.WriteAllText(filename, text);
    }

    [Fact]
    public async Task Large_mixed_project_analyzes_closed_sources_and_then_tracks_edits()
    {
        Write("tsconfig.json", """{"compilerOptions":{"paths":{"@ui/*":["./src/*"]}}}""");
        Write("src/model.ts", "export function cost(n: number) {return n;} ");
        Write("test/tsconfig.json", "{}");
        Write("test/other.ts", "import {cost} from '../src/model';");
        const string body = "import {cost} from '@ui/model';\nexport const title = cost('a');";
        Write("src/screen.tsx", body);
        Write("src/another.tsx", "import {cost} from './model'; export const amount = cost(4);");
        for (int i = 0; i < 128; i++)
            Write($"src/data{i}.ts", $"export const label = '{new string('a', 9500)}';");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Token);
        var entry = await project.OpenAsync("src/screen.tsx", Token);
        using var model = await TypeScriptProject.LoadAsync(project, entry.Path, Token);
        Assert.Equal(131, model.SourceCount);
        Assert.False(model.Contains("test/other.ts"));
        var screen = model.Open(entry.Path, entry.Editor);
        async Task<LanguageAnalysis> Analyze() =>
            await screen.Language.Analyzer!.AnalyzeAsync(screen.Buffer.Snapshot, Token);
        Assert.Equal("TS2345", Assert.Single((await Analyze()).Diagnostics).Code);
        Assert.Single(project.Buffers);

        var result = await screen.Language.Navigation!.GetTargetsAsync(entry.Editor.Snapshot,
            body.LastIndexOf("cost", StringComparison.Ordinal), SymbolQuery.Definition, Token);
        var target = result!.ExternalDefinition!;
        Assert.True(model.IsCurrent(target));
        Assert.Empty(result.ExternalReferences);
        var file = await model.RevealAsync(project, target.Uri, target.Snapshot, Token);
        Assert.Same(file.Editor.Snapshot, target.Snapshot);
        var provider = model.Open(file.Path, file.Editor);
        file.Editor.Replace(default, file.Editor.End, "export function cost(n: string) {return n;}");
        Assert.False(model.IsCurrent(target));
        var clean = await Analyze();
        Assert.True(clean.HasDiagnosticReport);
        Assert.Empty(clean.Diagnostics);
        file.Editor.Undo();
        Assert.Equal("TS2345", Assert.Single((await Analyze()).Diagnostics).Code);
        var links = await provider.Language.Navigation!.GetTargetsAsync(file.Editor.Snapshot, 17, SymbolQuery.References, Token);
        Assert.Contains(links!.ExternalReferences, item => item.Uri == screen.Uri);
        Assert.Contains(links.ExternalReferences, item => item.Uri.AbsolutePath == "/project/src/another.tsx");
        Assert.Equal(2, project.Buffers.Count);
    }

    [Fact]
    public async Task Nested_scope_uses_its_own_settings_and_does_not_adopt_changed_disk_text()
    {
        Write("tsconfig.json", """{"compilerOptions":{"paths":{"@lib":["./other"]}}}""");
        Write("other.ts", "export const x = 2;");
        Write("app/tsconfig.json", """{"compilerOptions":{"paths":{"@lib":["./lib"]}}}""");
        Write("app/lib.ts", "export const x = 1;");
        Write("app/main.ts", "import {x} from '@lib'; export const y=x;");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Token);
        using var model = await TypeScriptProject.LoadAsync(project, "app/main.ts", Token);
        Assert.Equal(2, model.SourceCount);
        var deps = await model.DependenciesAsync(Token);
        var target = Assert.Single(deps!.Imports).Target!;
        Assert.Equal("/project/app/lib.ts", target.AbsolutePath);
        Write("app/lib.ts", "export const price = 2;");
        await Assert.ThrowsAsync<IOException>(() => model.RevealAsync(project, target, null, Token));
        Assert.Empty(project.Buffers);
    }

    [Fact]
    public async Task Missing_packages_remain_in_problems_but_local_errors_stay_inline()
    {
        Write("tsconfig.json", """{"compilerOptions":{"paths":{"@app/*":["./src/*"]}}}""");
        Write("main.tsx", """
            import { Widget } from "foreign-ui";
            import { x } from "@app/missing";
            import { y } from "./absent";
            function add(n: number) { return n + 1; }
            const bad = add("bad");
            const view = <Widget render={(value) => <div>{value}</div>} />;
            """);
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Token);
        var entry = await project.OpenAsync("main.tsx", Token);
        using var model = await TypeScriptProject.LoadAsync(project, entry.Path, Token);
        var screen = model.Open(entry.Path, entry.Editor);
        var snapshot = entry.Editor.Snapshot;
        var language = screen.Language;
        var report = await language.Analyzer!.AnalyzeAsync(snapshot, Token);
        Assert.True(report.HasDiagnosticReport);
        Assert.Contains(report.Notices, d => d.Code == "TS2307");
        var inline = language.IndexDiagnostics(snapshot, report.Diagnostics, Token)!.Items;
        Assert.Equal(2, inline.Count(d => d.Code == "TS2307"));
        Assert.Contains(inline, d => d.Code == "TS2345");
        Assert.DoesNotContain(inline, d => d.Code is "TS7006" or "TS7026");
        var problems = new ProjectDiagnostics();
        problems.Remember(snapshot, language, report);
        var hits = problems.Collect([new(entry.Path, entry.Path, snapshot, language)]);
        Assert.Contains(hits, h => h.IsInformation && h.Detail.Contains("foreign-ui", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.IsInformation && h.Name.EndsWith("TS7006", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.IsInformation && h.Name.EndsWith("TS7026", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Routed_file_names_preserve_identity_and_cannot_open_under_a_different_root()
    {
        const string path = "pages/ui components/[id] #1%.tsx";
        Write(path, "export const title = 'demo';");
        using var files = new FileProject(root.FullName);
        await files.RefreshAsync(Token);
        using var model = await TypeScriptProject.LoadAsync(files, path, Token);
        var uri = model.GetUri(path)!;
        Assert.Empty(uri.Fragment);
        using var other = new FileProject(root.FullName);
        await other.RefreshAsync(Token);
        await Assert.ThrowsAsync<IOException>(() => model.RevealAsync(other, uri, null, Token));
        var file = await model.RevealAsync(files, uri, null, Token);
        var doc = model.Open(path, file.Editor);
        Assert.Equal(uri, doc.Uri);
        Assert.True((await doc.Language.Analyzer!.AnalyzeAsync(file.Editor.Snapshot, Token)).HasDiagnosticReport);
        model.Close(doc);
        Assert.Null(model.Find(uri));
        Assert.True(model.Contains(path));
    }

    public void Dispose() => root.Delete(true);
}
