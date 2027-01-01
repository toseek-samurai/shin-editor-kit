using System.Text.Json;
using EditorKit.Core;
using EditorKit.Files;

namespace EditorKit.TypeScriptProjects;

public sealed partial class TypeScriptProject
{
    private const int CatalogUnits = 5_000_000, CatalogFiles = 1024;
    private Dictionary<string, EditorDocument>? catalog;
    private FileProject? owner;
    internal bool IsCatalog => catalog != null;
    public int SourceCount => current.Files.Count;
    public bool Contains(string path) => current.Files.ContainsKey(Root + path);
    public Uri? GetUri(string path) => current.Files.GetValueOrDefault(Root + path)?.Uri;

    private static Uri DocumentUri(string name) =>
        new("typescript://workspace" + string.Join('/', name.Split('/').Select(Uri.EscapeDataString)));

    private static string DocumentPath(Uri uri) => Uri.UnescapeDataString(uri.AbsolutePath);

    /// <summary>Load one local config scope. Unopened source documents have no editor bindings or undo history.</summary>
    public static async Task<TypeScriptProject> LoadAsync(FileProject project, string entry, CancellationToken token = default)
    {
        var scope = await project.ReadImportScopeAsync(new TypeScriptImports(), entry, true, token);
        var model = await Task.Run(() => Load(scope, entry, token), token);
        if (token.IsCancellationRequested || !scope.IsCurrent(project))
        {
            model.Dispose();
            token.ThrowIfCancellationRequested();
            throw new IOException("Sources changed while loading TypeScript.");
        }
        model.owner = project;
        return model;
    }

    private static TypeScriptProject Load(FileImportScope scope, string entry, CancellationToken token)
    {
        string Config(string path)
        {
            for (int slash = path.LastIndexOf('/'); slash >= 0; slash = path.LastIndexOf('/'))
            {
                path = path[..slash];
                var config = path + "/tsconfig.json";
                if (scope.Inputs.ContainsKey(config)) return config;
            }
            return "tsconfig.json";
        }

        var settings = new TypeScriptSettings(scope.Inputs);
        var config = Config(entry);
        var documents = new Dictionary<string, EditorDocument>(StringComparer.Ordinal);
        var files = new Dictionary<string, File>(StringComparer.Ordinal);
        int units = 0;
        foreach (var path in scope.Paths)
        {
            token.ThrowIfCancellationRequested();
            if (Config(path) != config) continue;
            var text = scope.Inputs[path];
            if (path.Length > 512 || files.Count >= CatalogFiles || text.Length > MaxUnits ||
                (units += text.Length) > CatalogUnits)
                throw new InvalidDataException("Unsupported TypeScript path or project size.");
            var name = Root + path;
            var doc = new EditorDocument(text);
            documents.Add(name, doc);
            files.Add(name, new(DocumentUri(name), doc.Snapshot, true));
        }
        return new TypeScriptProject(settings, Root + entry) { catalog = documents, current = new(files) };
    }

    /// <summary>Resolve a virtual definition and preserve snapshot identity when first opening it.</summary>
    public async Task<FileBuffer> RevealAsync(FileProject project, Uri uri, TextSnapshot? expected, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string name = DocumentPath(uri);
        if (project != owner || catalog == null || !current.Files.TryGetValue(name, out var target) || target.Uri != uri ||
            expected != null && expected != target.Text)
            throw new IOException("TypeScript location is outdated.");
        string path = name[Root.Length..];
        var file = catalog.TryGetValue(name, out var doc)
            ? await project.OpenPreparedAsync(path, doc, token) : await project.OpenAsync(path, token);
        if (disposed || file.Editor.Snapshot != target.Text || file.Status != DiskStatus.Current)
            throw new IOException("TypeScript location is outdated.");
        return file;
    }

    // Each acknowledged table contains opaque per-file IDs, never snapshots or source strings.
    // The worst JSON escaping expands one UTF-16 unit to six bytes.
    private static List<byte[]> EncodeChanges(Revision revision, Dictionary<string, object>? baseline, CancellationToken token)
    {
        var frames = new List<byte[]>();
        if (ReferenceEquals(revision.Versions, baseline)) return frames;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        int units = 0;
        foreach (var (name, file) in revision.Files)
        {
            token.ThrowIfCancellationRequested();
            if (baseline?.GetValueOrDefault(name) == file.Id) continue;
            int size = file.Text.Length + name.Length + 8;
            if (units + size > 165_000 && files.Count > 0) Flush();
            files.Add(name, file.Text.GetText());
            units += size;
        }
        if (files.Count > 0) Flush();
        return frames;

        void Flush()
        {
            frames.Add(JsonSerializer.SerializeToUtf8Bytes(new { op = "stage", files }));
            files.Clear();
            units = 0;
        }
    }
}
