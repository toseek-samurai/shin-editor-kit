using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Files;

public sealed record FileMatch(string Path, int Line, int Column, int Length, string Preview)
{
    internal object? Version { get; init; }
    public string Location => $"{Path}:{Line + 1}";
}
public sealed record FileMatches(ImmutableArray<FileMatch> Items, bool More, int Skipped);

public sealed partial class FileProject
{
    public Task<FileMatches> SearchAsync(string query, bool matchCase = false, bool wholeWord = false,
        int limit = 300, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (limit is < 1 or > 2000 || query.Length is 0 or > 512) throw new ArgumentOutOfRangeException();
        var catalog = Index;
        var overlays = open.ToDictionary(p => p.Key, p => p.Value.Editor.Snapshot);
        return Search();

        async Task<FileMatches> Search()
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            var ct = linked.Token;
            return await Task.Run(() =>
            {
                int skipped = catalog.Oversized;
                var hits = ImmutableArray.CreateBuilder<FileMatch>();
                foreach (string path in catalog.Files.Select(f => f.Path).Union(overlays.Keys))
                {
                    ct.ThrowIfCancellationRequested();
                    TextSnapshot text;
                    object version;
                    if (overlays.TryGetValue(path, out var current))
                    {
                        text = current;
                        version = new WeakReference<TextSnapshot>(current);
                    }
                    else
                    {
                        try
                        {
                            var file = disk.Read(path);
                            if (!file.Text.Contains(query, matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                                continue;
                            text = new EditorDocument(file.Text).Snapshot;
                            version = file.Fingerprint;
                        }
                        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                        { skipped++; continue; }
                    }
                    var matches = SearchResults.Find(text, query, matchCase, wholeWord, ct);
                    for (int i = 0; i < matches.Count; i++)
                    {
                        if (hits.Count == limit) return new FileMatches(hits.ToImmutable(), true, skipped);
                        var (start, _) = matches[i];
                        int left = Math.Max(0, start.Column - 48);
                        var preview = text.GetLineSlice(start.Line, left, Math.Min(180, text.GetLineLength(start.Line) - left));
                        hits.Add(new(path, start.Line, start.Column, matches.LengthAt(i), preview.Trim()) { Version = version });
                    }
                }
                return new FileMatches(hits.ToImmutable(), false, skipped);
            }, ct).ConfigureAwait(false);
        }
    }

    public async Task<FileBuffer> RevealAsync(FileMatch match, CancellationToken token = default)
    {
        var file = await OpenAsync(match.Path, token);
        bool valid = match.Version switch
        {
            WeakReference<TextSnapshot> weak => weak.TryGetTarget(out var text) && text == file.Editor.Snapshot,
            string stamp => file.Stamp == stamp && !file.Editor.IsModified && file.Status == DiskStatus.Current,
            _ => false
        };
        if (!valid) throw new IOException("The search result has changed. Search again.");
        return file;
    }
}
