using EditorKit.Core;

namespace EditorKit.Files;

/// <summary>A bounded read of the catalog, not an authorization to write. Discard after the query.</summary>
public sealed class FileImportScope
{
    private readonly FileIndex index;
    private readonly Dictionary<string, TextSnapshot> overlays;
    private readonly Dictionary<string, string> fingerprints;

    internal FileImportScope(FileIndex index, Dictionary<string, TextSnapshot> overlays,
        string[] paths, Dictionary<string, string> inputs, Dictionary<string, string> fingerprints)
    {
        this.index = index;
        this.overlays = overlays;
        Paths = paths;
        Inputs = inputs;
        this.fingerprints = fingerprints;
    }

    public IReadOnlyList<string> Paths { get; }
    public IReadOnlyDictionary<string, string> Inputs { get; }

    public bool IsCurrent(FileProject project) => project.Index == index && project.Buffers.Count == overlays.Count &&
        project.Buffers.All(file => overlays.GetValueOrDefault(file.Path) == file.Editor.Snapshot);

    /// <summary>Only a bounded excerpt and a revision guard survive the read.</summary>
    public FileMatch Location(string path, int offset, int length, int line, int column)
    {
        var text = Inputs[path];
        if (line < 0 || column < 0 || offset < column || length < 0 || offset > text.Length - length)
            throw new InvalidDataException("Invalid import location.");
        int start = offset - Math.Min(column, 70);
        var excerpt = text.AsSpan(start, Math.Min(180, text.Length - start));
        int end = excerpt.IndexOfAny('\r', '\n');
        return new FileMatch(path, line, column, length, (end < 0 ? excerpt : excerpt[..end]).Trim().ToString())
        {
            Version = overlays.TryGetValue(path, out var snapshot) ? new WeakReference<TextSnapshot>(snapshot) : fingerprints[path]
        };
    }
}

public sealed partial class FileProject
{
    private const int MaxImportFiles = 4096, MaxImportBytes = 32 * 1024 * 1024;

    /// <summary>Forward lookup only needs the caller and config text; reverse lookup reads other callers too.</summary>
    public Task<FileImportScope> ReadImportScopeAsync(IFileImports imports, string source, bool reverse,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var index = Index;
        var overlays = open.ToDictionary(pair => pair.Key, pair => pair.Value.Editor.Snapshot);
        return Capture();

        async Task<FileImportScope> Capture()
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            var ct = linked.Token;
            return await Task.Run(() =>
            {
                var entries = index.Files.Where(f => imports.Includes(f.Path)).ToArray();
                if (entries.Length > MaxImportFiles || index.OversizedPaths.Any(imports.Includes))
                    throw new IOException("Choose a smaller folder to inspect imports.");
                var paths = entries.Where(f => imports.Supports(f.Path)).Select(f => f.Path).ToArray();
                if (!paths.Contains(source, StringComparer.Ordinal)) throw new IOException("Unknown script.");
                var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
                var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
                long bytes = 0;
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!reverse && entry.Path != source && !imports.IsConfiguration(entry.Path)) continue;
                    string text;
                    if (overlays.TryGetValue(entry.Path, out var draft)) text = draft.GetText();
                    else
                    {
                        var file = disk.Read(entry.Path);
                        text = file.Text;
                        fingerprints.Add(entry.Path, file.Fingerprint);
                    }
                    if ((bytes += System.Text.Encoding.UTF8.GetByteCount(text)) > MaxImportBytes)
                        throw new IOException("Too much source text to inspect imports.");
                    inputs.Add(entry.Path, text);
                }
                return new FileImportScope(index, overlays, paths, inputs, fingerprints);
            }, ct).ConfigureAwait(false);
        }
    }
}
