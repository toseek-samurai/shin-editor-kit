using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Workspace;

namespace EditorKit.TypeScriptProjects;

public sealed record ProjectImport(Uri Source, Uri? Target, TextSpan Span, string Specifier);
public sealed record ProjectDependencies(DependencyGraph<Uri> Graph, ImmutableArray<ProjectImport> Imports);

/// <summary>One owner thread. No filesystem lookup, emit, source execution, or project configuration discovery.</summary>
public sealed partial class TypeScriptProject : IDisposable
{
    private const string Root = "/project/";
    private const int MaxFiles = 64, MaxUnits = 160_000;
    private readonly EditorWorkspace workspace = new();
    private readonly ConditionalWeakTable<RenamePreview, object> previews = new();
    private readonly TypeScriptWorker worker;
    private readonly Dictionary<string, (WorkspaceDocument Document, Action<TextChange> Handler)> open = new(StringComparer.Ordinal);
    private volatile Revision current = new([]);
    private bool disposed;

    public TypeScriptProject() : this(new TypeScriptSettings([])) { }

    public TypeScriptProject(TypeScriptSettings settings) : this(settings, null) { }

    private TypeScriptProject(TypeScriptSettings settings, string? entry)
    {
        if (entry == null && settings.Files.Keys.Any(path => path.EndsWith("/tsconfig.json", StringComparison.Ordinal)))
            throw new InvalidDataException("Interactive analysis requires a single tsconfig scope.");
        worker = new(() => Start(settings, entry));
    }

    private static (ProcessStartInfo, byte[]) Start(TypeScriptSettings settings, string? entry)
    {
        // Verify both executables and all declaration assets via the published SDK.
        _ = TypeScriptRuntime.CreateProvider();
        string directory = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript");
        string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        var start = TypeScriptWorker.StartInfo(Path.Combine(directory, "node" + suffix),
            Path.Combine(directory, "common", "lib", "typescript.js"),
            TypeScriptOutputProvider.ReadScript("TypeScriptHints.cjs") + "\n" +
            TypeScriptOutputProvider.ReadScript("TypeScriptEdits.cjs") + "\n" +
            TypeScriptSettings.Script("ModuleSettings.cjs") + "\n" +
            TypeScriptSettings.Script("CatalogDiagnostics.cjs") + "\n" + TypeScriptSettings.Script("Project.cjs"));
        start.ArgumentList.Add(Path.Combine(directory, "tsc" + suffix));
        return (start, JsonSerializer.SerializeToUtf8Bytes(new { op = "init", configs = settings.Files, entry }));
    }

    internal sealed record File(Uri Uri, TextSnapshot Text, bool ReadOnly)
    {
        internal readonly object Id = new();
    }

    internal sealed class Revision(Dictionary<string, File> files)
    {
        public readonly Dictionary<string, File> Files = files;
        public volatile ProjectDependencies? Dependencies;
        public volatile ProjectHit[]? Symbols;
        public readonly object Stamp = new();
        internal readonly Dictionary<string, object> Versions = files.ToDictionary(p => p.Key, p => p.Value.Id);
    }

    internal Revision Current => current;
    /// <summary>Allows a host to retain syntax highlighting when compiler configuration is unavailable.</summary>
    public async Task<bool> IsReadyAsync(CancellationToken token = default) =>
        (await Request(current, "ready", token).ConfigureAwait(false)).ValueKind == JsonValueKind.True;

    public ProjectDependencies? Dependencies => current.Dependencies;
    public bool IsCurrent(RenamePreview preview) =>
        previews.TryGetValue(preview, out var stamp) && ReferenceEquals(stamp, current.Stamp);
    internal RenamePreview Track(RenamePreview preview, Revision revision)
    {
        previews.Add(preview, revision.Stamp);
        return preview;
    }
    public bool IsCurrent(DocumentLocation location) => workspace.IsCurrent(location) ||
        IsCatalog && location.Uri.IsAbsoluteUri && current.Files.TryGetValue(DocumentPath(location.Uri), out var file) &&
        file.Uri == location.Uri && file.Text == location.Snapshot && location.Span.Fits(file.Text.Length);
    public bool TryApplyRename(RenamePreview preview) => workspace.TryApplyRename(preview, IsCurrent);
    public WorkspaceDocument? Find(Uri uri) => workspace.Find(uri);
    private static ContextKey<object> Key(string path) => new(path);

    public WorkspaceDocument Open(string relativePath, EditorDocument buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (IsCatalog ? !Contains(relativePath) :
            relativePath.Length > 240 || !relativePath.EndsWith(".ts", StringComparison.Ordinal) ||
            relativePath.Split('/').Any(part => part is "" or "." or ".." or "node_modules" ||
                !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ArgumentException("Expected a virtual project script path.", nameof(relativePath));
        if (!IsCatalog && open.Count >= MaxFiles) throw new InvalidOperationException("Too many TypeScript files.");
        var path = Root + relativePath;
        var uri = DocumentUri(path);
        var doc = workspace.Open(uri, buffer, facts =>
        {
            facts.Get(Key(path));
            var provider = new ModuleLanguage(this, path);
            return new(provider, provider) { Navigation = provider, Rename = provider, Signatures = provider, CodeActions = provider };
        });
        void Changed(TextChange change) => Update(path, false);
        open.Add(path, (doc, Changed));
        buffer.Changed += Changed;
        catalog?.Remove(path);
        Update(path, true);
        return doc;
    }

    public void Close(WorkspaceDocument document)
    {
        var path = DocumentPath(document.Uri);
        if (!open.TryGetValue(path, out var entry) || entry.Document != document) return;
        open.Remove(path);
        document.Buffer.Changed -= entry.Handler;
        workspace.Close(document.Uri);
        workspace.Publish(Key(path), null);
        if (catalog != null) catalog[path] = new EditorDocument(document.Buffer.GetText());
        Update(path, true);
    }

    private void Update(string changed, bool topology)
    {
        var previous = current;
        // A workspace batch installs every buffer before raising the first event.
        if (!topology && previous.Files[changed].Text == open[changed].Document.Buffer.Snapshot) return;
        var files = new Dictionary<string, File>(previous.Files, StringComparer.Ordinal);
        if (!open.ContainsKey(changed))
        {
            if (catalog == null) files.Remove(changed);
            else files[changed] = new(previous.Files[changed].Uri, catalog[changed].Snapshot, true);
        }
        foreach (var (name, entry) in open)
        {
            var doc = entry.Document;
            if (!files.TryGetValue(name, out var old) || old.Text != doc.Buffer.Snapshot || old.ReadOnly != doc.Buffer.IsReadOnly)
                files[name] = new File(doc.Uri, doc.Buffer.Snapshot, doc.Buffer.IsReadOnly);
        }
        var next = new Revision(files);
        current = next;
        // A newly added file can satisfy an unresolved import. Only use precise
        // reverse edges if they came from the exact revision before this edit.
        HashSet<Uri>? affected = null;
        if (!topology && previous.Dependencies is { } deps)
        {
            affected = [];
            foreach (var (name, file) in next.Files)
                if (previous.Files[name].Text != file.Text)
                    affected.UnionWith(deps.Graph.Distances(file.Uri, reverse: true).Keys);
        }
        foreach (var name in open.Keys)
        {
            var file = next.Files[name];
            if ((topology ? name != changed : previous.Files[name].Text == file.Text) &&
                (affected == null || affected.Contains(file.Uri)))
                workspace.Publish(Key(name), next.Stamp);
        }
    }

    internal async Task<JsonElement> Request(Revision revision, string op, CancellationToken token,
        string? file = null, int at = 0, string? newName = null, int length = 0)
    {
        token.ThrowIfCancellationRequested();
        if (revision != current || revision.Files.Values.Sum(f => (long)f.Text.Length) > (IsCatalog ? CatalogUnits : MaxUnits) ||
            revision.Files.Values.Any(f => f.Text.Length > MaxUnits)) return default;
        var result = await worker.SendFramesAsync(revision.Versions, previous =>
        {
            var baseline = previous as Dictionary<string, object>;
            bool reset = baseline == null || baseline.Keys.Any(name => !revision.Files.ContainsKey(name));
            var frames = EncodeChanges(revision, reset ? null : baseline, token);
            frames.Add(JsonSerializer.SerializeToUtf8Bytes(new { op, file, at, newName, length, reset }));
            return frames;
        }, token).ConfigureAwait(false);
        return revision == current ? result : default;
    }

    public async Task<ProjectHit[]> SymbolsAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var revision = current;
        if (revision.Symbols is { } cached) return [.. cached];
        var response = await Request(revision, "symbols", token).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<ProjectHit>();
        foreach (var row in response.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = row[0].GetString()!;
            if (!revision.Files.TryGetValue(path, out var file)) continue;
            var range = new TextSpan(row[3].GetInt32(), row[4].GetInt32());
            if (!range.Fits(file.Text.Length)) continue;
            hits.Add(new(file.Uri.AbsoluteUri, row[1].GetString()!, $"{row[2].GetString()}  /  {path[Root.Length..]}", file.Text, range));
        }
        if (revision != current) return [];
        revision.Symbols = [.. hits];
        return [.. revision.Symbols];
    }

    public async Task<ProjectDependencies?> DependenciesAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var revision = current;
        if (revision.Dependencies is { } cached) return cached;
        var response = await Request(revision, "imports", token).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Array) return null;
        var imports = ImmutableArray.CreateBuilder<ProjectImport>();
        foreach (var row in response.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var from = revision.Files[row[0].GetString()!];
            var target = row[1].GetString() is { } to ? revision.Files[to].Uri : null;
            var range = new TextSpan(row[2].GetInt32(), row[3].GetInt32());
            if (!range.Fits(from.Text.Length)) return null;
            imports.Add(new(from.Uri, target, range, row[4].GetString()!));
        }
        var edges = imports.Where(i => i.Target != null).ToLookup(i => i.Source, i => i.Target!);
        var graph = new DependencyGraph<Uri>(revision.Files.Values.Select(f => f.Uri), uri => edges[uri]);
        if (revision != current) return null;
        return revision.Dependencies = new(graph, imports.ToImmutable());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var entry in open.Values) entry.Document.Buffer.Changed -= entry.Handler;
        open.Clear();
        catalog?.Clear();
        owner = null;
        current = new([]);
        workspace.Dispose();
        worker.Dispose();
    }
}
