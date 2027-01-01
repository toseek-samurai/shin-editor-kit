using System.Text;
using EditorKit.Files;
using EditorKit.TypeScriptProjects;

namespace EditorKit.Workspace.Tests;

public sealed class FileProjectTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("editor-files-");
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private string PathOf(string path) => Path.Combine(root.FullName, path);
    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(path))!);
        File.WriteAllText(PathOf(path), text);
    }

    [Fact]
    public async Task Index_and_mutations_respect_exclusions_and_do_not_follow_links()
    {
        Write("src/view.cs", "text");
        Write("src/.gitignore", "private*.cs\n");
        Write("src/private2.cs", "private");
        Write(".gitignore", "cache/\nignored.ts\n");
        Write("cache/view.cs", "cached");
        Write("obj/build.cs", "generated");
        Write("node_modules/a/a.ts", "lib");
        Write(".env", "x");
        Write("photo.png", "fake");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(PathOf("linked"), PathOf("src"));
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        Assert.Equal("src/view.cs", Assert.Single(project.Index.Files).Path);
        await Assert.ThrowsAsync<ArgumentException>(() => project.CreateAsync("../escape.cs", token: Stop));
        await Assert.ThrowsAsync<ArgumentException>(() => project.CreateAsync(".hidden.cs", token: Stop));
        await Assert.ThrowsAsync<IOException>(() => project.CreateAsync("ignored.ts", token: Stop));
        await Assert.ThrowsAsync<IOException>(() => project.CreateAsync("src/view.cs", token: Stop));
        if (!OperatingSystem.IsWindows())
            await Assert.ThrowsAsync<IOException>(() => project.CreateAsync("linked/file.cs", token: Stop));
        Assert.Equal("text", File.ReadAllText(PathOf("src/view.cs")));
    }

    [Fact]
    public async Task Search_reads_unsaved_text_and_rejects_stale_hits()
    {
        Write("a.txt", "before\r\n\u00e9 tree");
        Write("b.txt", "TREE");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        var file = await project.OpenAsync("a.txt", Stop);
        var old = await project.SearchAsync("tree", token: Stop);
        Assert.Equal(2, old.Items.Length);
        file.Editor.Replace(default, file.Editor.End, "some draft\nDraft here");
        Assert.Same(file, await project.OpenAsync("a.txt", Stop));
        Assert.Single((await project.SearchAsync("tree", token: Stop)).Items);
        var result = await project.SearchAsync("draft", limit: 1, token: Stop);
        Assert.True(result.More);
        Assert.Same(file, await project.RevealAsync(Assert.Single(result.Items), Stop));
        await Assert.ThrowsAsync<IOException>(() => project.RevealAsync(old.Items[0], Stop));
        Write("b.txt", "changed");
        await Assert.ThrowsAsync<IOException>(() => project.RevealAsync(old.Items[1], Stop));
        Assert.False(project.Close(file));
    }

    [Fact]
    public async Task Reload_preserves_dirty_work_and_save_preserves_bom_and_crlf()
    {
        File.WriteAllText(PathOf("data.txt"), "a\r\nb", Encoding.UTF8);
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        var file = await project.OpenAsync("data.txt", Stop);
        file.Editor.Replace(default, default, "prefix");
        await project.SaveAsync(file, Stop);
        Assert.Equal(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("prefixa\r\nb")), File.ReadAllBytes(PathOf(file.Path)));
        Write(file.Path, "outside");
        await project.RefreshAsync(Stop);
        Assert.Equal("outside", file.Editor.GetText());
        Assert.False(file.Editor.IsModified);
        file.Editor.Replace(default, default, "draft ");
        Write(file.Path, "someone");
        await Assert.ThrowsAsync<IOException>(() => project.SaveAsync(file, Stop));
        await project.RefreshAsync(Stop);
        Assert.Equal(DiskStatus.Changed, file.Status);
        Assert.Equal("draft outside", file.Editor.GetText());
        Assert.Equal("someone", File.ReadAllText(PathOf(file.Path)));
        await project.ReloadAsync(file, Stop);
        Assert.Equal("someone", file.Editor.GetText());
        File.Delete(PathOf(file.Path));
        await project.RefreshAsync(Stop);
        Assert.Equal(DiskStatus.Missing, file.Status);
        await Assert.ThrowsAsync<IOException>(() => project.SaveAsync(file, Stop));
        Assert.False(File.Exists(PathOf(file.Path)));
    }

    [Fact]
    public async Task Watcher_signals_external_changes_and_can_pause()
    {
        using var project = new FileProject(root.FullName);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        project.DiskChanged += () => signal.TrySetResult();
        project.Watch(true);
        Write("new.cs", "class C {}");
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(6), Stop);
        project.Watch(false);
        Assert.False(project.IsWatching);
        await project.RefreshAsync(Stop);
        Assert.Single(project.Index.Files);
    }

    [Fact]
    public async Task Direct_links_use_the_unsaved_overlay_without_opening_every_file()
    {
        Write("src/ui/date.ts", "export const date = 1;");
        Write("src/ui/unused.ts", "export const date = 2;");
        Write("tsconfig.json", """{"compilerOptions":{"paths":{"@cc/ui/*":["./src/ui/*"]}}}""");
        Write("src/home.tsx", "export * from '@cc/ui/unused';");
        Write("src/data.js", "const load = () => import('./ui/date');");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        var importer = await project.OpenAsync("src/home.tsx", Stop);
        var planner = new TypeScriptImports();
        var stale = await project.ReadImportScopeAsync(planner, "src/ui/date.ts", true, Stop);
        importer.Editor.Replace(default, importer.Editor.End, "import '@cc/ui/date'; export * from '@cc/ui/date.js';");
        Assert.False(stale.IsCurrent(project));
        Assert.Equal(new ImportLink("src/ui/date.ts", null), Assert.Single(await planner.LinkedFilesAsync(project, importer.Path, false, Stop)));
        var callers = await planner.LinkedFilesAsync(project, "src/ui/date.ts", true, Stop);
        Assert.Equal(["src/data.js", "src/home.tsx"], callers.Select(c => c.Path).Order());
        Assert.Empty(await planner.LinkedFilesAsync(project, "src/ui/unused.ts", true, Stop));
        Assert.Single(project.Buffers);
        Assert.True(importer.Editor.IsModified);
        var draft = callers.Single(c => c.Path == importer.Path).Site!;
        Assert.Same(importer, await project.RevealAsync(draft, Stop));
        Assert.Equal("@cc/ui/date", draft.Preview.Substring(draft.Column, draft.Length));
        var unopened = callers.Single(c => c.Path == "src/data.js").Site!;
        Write("src/data.js", "const changed = true;");
        await Assert.ThrowsAsync<IOException>(() => project.RevealAsync(unopened, Stop));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => planner.LinkedFilesAsync(project, importer.Path, true, new(true)));
    }

    [Fact]
    public async Task Alias_review_tracks_config_and_preserves_the_consumers_spelling()
    {
        Write("src/ui/date.ts", "export const date = 1;");
        const string settings = """
            { // aliases
              "compilerOptions": { "paths": { "@cc/ui/*": ["./missing/*", "./src/ui/*"] } },
            }
            """;
        Write("tsconfig.json", settings);
        Write("src/home.tsx", "import {date} from '@cc/ui/date'; const x = import('@cc/ui/date.js');");
        Write("tests/tsconfig.json", """{"extends":"../tsconfig.json","compilerOptions":{"paths":{"@cc/ui/*":["../build/*"]}}}""");
        Write("tests/view.ts", "export * from '@cc/ui/date';");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        Task<FileRename> Review() => project.PreviewRenameAsync("src/ui/date.ts", "src/ui/calendar.ts", new TypeScriptImports(), Stop);
        var stale = await Review();
        Assert.Equal(["@cc/ui/calendar", "@cc/ui/calendar.js"], stale.Edits.Select(e => e.After));
        Write("tsconfig.json", "{}");
        await Assert.ThrowsAsync<IOException>(() => project.ApplyRenameAsync(stale, Stop));
        Assert.True(File.Exists(PathOf(stale.Source)));
        Write("tsconfig.json", settings);
        var file = await project.OpenAsync("tsconfig.json", Stop);
        file.Editor.Replace(default, file.Editor.End, "{}");
        await Assert.ThrowsAsync<IOException>(Review);
        file.Editor.Undo();
        await project.ApplyRenameAsync(await Review(), Stop);
        Assert.Contains("@cc/ui/calendar.js", File.ReadAllText(PathOf("src/home.tsx")), StringComparison.Ordinal);
        Assert.Equal("export * from '@cc/ui/date';", File.ReadAllText(PathOf("tests/view.ts")));
    }

    [Theory]
    [InlineData("""{"extends":"../external.json"}""")]
    [InlineData("""{"compilerOptions":{"paths":{"exact":["./a.ts"]}}}""")]
    [InlineData("""{"compilerOptions":{"paths":{"*":["../*"]}}}""")]
    [InlineData("{")]
    public async Task Refuses_an_unverifiable_alias_move(string config)
    {
        Write("a.ts", "export const a = 1;");
        Write("b.ts", "export * from 'exact';");
        Write("tsconfig.json", config);
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        await Assert.ThrowsAsync<IOException>(() => project.PreviewRenameAsync("a.ts", "c.ts", new TypeScriptImports(), Stop));
        Assert.True(File.Exists(PathOf("a.ts")));
    }

    [Fact]
    public async Task TypeScript_move_updates_inbound_and_outbound_imports_but_not_text_or_comments()
    {
        Write("src/cost.ts", "export { tax } from './tax';");
        Write("src/tax.ts", "export const tax = 3;");
        Write("main.tsx", "import { tax } from './src/cost';\n// './src/cost'\nconst s = './src/cost';\nconst p = import('./src/cost.js');");
        Write("dest/main.js", "const cost = require('../src/cost');");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        var active = await project.OpenAsync("src/cost.ts", Stop);
        var entry = await project.OpenAsync("main.tsx", Stop);
        var plan = await project.PreviewRenameAsync(active.Path, "dest/price.ts", new TypeScriptImports(), Stop);
        Assert.Equal(4, plan.Edits.Length);
        Assert.False(File.Exists(PathOf(plan.Target)));
        await project.ApplyRenameAsync(plan, Stop);
        Assert.False(File.Exists(PathOf(plan.Source)));
        Assert.Equal("export { tax } from '../src/tax';", active.Editor.GetText());
        Assert.Equal("const cost = require('./price');", File.ReadAllText(PathOf("dest/main.js")));
        Assert.Equal("import { tax } from './dest/price';\n// './src/cost'\nconst s = './src/cost';\nconst p = import('./dest/price.js');", entry.Editor.GetText());
        Assert.False(project.HasChanges);
        Assert.Same(active, project.Find(plan.Target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => project.ApplyRenameAsync(plan, Stop));
    }

    [Fact]
    public async Task Oversized_non_scripts_do_not_block_import_review_but_unknown_script_coverage_does()
    {
        Write("entry.ts", "export const answer = 42;");
        Write("payload.json", new string(' ', ProjectDisk.MaxBytes + 1));
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        var plan = await project.PreviewRenameAsync("entry.ts", "value.ts", new TypeScriptImports(), Stop);
        Write("vendor-data.js", new string(' ', ProjectDisk.MaxBytes + 1));
        await Assert.ThrowsAsync<IOException>(() => project.ApplyRenameAsync(plan, Stop));
        Assert.True(File.Exists(PathOf("entry.ts")));
        Assert.False(File.Exists(PathOf("value.ts")));
    }

    [Fact]
    public async Task Stale_rename_never_writes_and_failed_batch_restores_earlier_files()
    {
        Write("a.ts", "export const x = 1");
        Write("b.ts", "import {x} from './a'");
        using var project = new FileProject(root.FullName);
        await project.RefreshAsync(Stop);
        var plan = await project.PreviewRenameAsync("a.ts", "new.ts", new TypeScriptImports(), Stop);
        Write("b.ts", "other edit");
        await Assert.ThrowsAsync<IOException>(() => project.ApplyRenameAsync(plan, Stop));
        Assert.Equal("other edit", File.ReadAllText(PathOf("b.ts")));
        Assert.False(File.Exists(PathOf("new.ts")));
        var disk = new ProjectDisk(root.FullName);
        var write = new DiskWrite("a.ts", "a.ts", disk.Read("a.ts").Fingerprint, "replacement", false);
        Assert.Throws<IOException>(() => new DiskBatch(disk).Commit([write, new(null,"b.ts",null,"bad",false)], Stop));
        Assert.Equal("export const x = 1", File.ReadAllText(PathOf("a.ts")));
        Assert.Empty(Directory.EnumerateFiles(root.FullName, ".editorkit-*"));
    }

    public void Dispose() => root.Delete(true);
}
