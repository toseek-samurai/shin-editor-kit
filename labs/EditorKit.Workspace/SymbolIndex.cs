using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>The adapter supplies identity, scope and exact editable ranges, not word matches.</summary>
public readonly record struct SymbolId(string Scope, string Kind, string Name);
public readonly record struct SymbolOccurrence(SymbolId Symbol, TextSpan Span, bool Declaration);

/// <summary>Owner-thread updates, immutable reads on language workers. Never resolves a URI from disk.</summary>
public sealed class SymbolIndex
{
    private sealed record Entry(TextSnapshot Text, bool ReadOnly, ImmutableArray<SymbolOccurrence> Items,
        Dictionary<string, string> Labels, int[] Hashes);
    private sealed record State(ImmutableDictionary<Uri, Entry> Documents, ImmutableHashSet<Uri> Pending)
    {
        public object Stamp { get; } = new();
    }

    private volatile State current = new(ImmutableDictionary<Uri, Entry>.Empty, ImmutableHashSet<Uri>.Empty);
    private readonly ConditionalWeakTable<RenamePreview, object> stamps = new();

    /// <summary>Search only adapter-provided declarations in the current revision.</summary>
    public ProjectHit[] Declarations(string filter, int limit = 80, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var state = current;
        var ranking = new ProjectSearch.Ranking<(Uri Uri, Entry Doc, SymbolOccurrence Symbol)>(filter, limit);
        foreach (var (uri, doc) in state.Documents)
        {
            token.ThrowIfCancellationRequested();
            if (state != current) return [];
            foreach (var item in doc.Items)
                if (item.Declaration && ranking.Add((uri, doc, item), item.Symbol.Name, doc.Labels[item.Symbol.Kind]))
                    return Finish();
        }
        return Finish();

        ProjectHit[] Finish() => state != current ? [] : [.. ranking.Results().Select(row =>
            new ProjectHit(row.Uri.AbsoluteUri, row.Symbol.Symbol.Name, row.Doc.Labels[row.Symbol.Symbol.Kind],
                row.Doc.Text, row.Symbol.Span))];
    }

    internal void Remove(Uri uri)
    {
        if (current.Documents.ContainsKey(uri)) current = new(current.Documents.Remove(uri), current.Pending.Add(uri));
    }

    internal void Forget(Uri uri)
    {
        if (current.Pending.Contains(uri)) current = new(current.Documents, current.Pending.Remove(uri));
    }

    internal void Set(Uri uri, TextSnapshot text, bool readOnly, IEnumerable<SymbolOccurrence> items)
    {
        var sorted = items.OrderBy(i => i.Span.Start).ToImmutableArray();
        int end = 0;
        foreach (var item in sorted)
        {
            if (item.Span.Length == 0 || item.Span.Start < end || !EditorWorkspace.Editable(text, item.Span))
                throw new ArgumentException("Invalid symbol range.", nameof(items));
            end = item.Span.End;
        }
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in sorted)
            if (item.Declaration && !labels.ContainsKey(item.Symbol.Kind))
                labels.Add(item.Symbol.Kind, $"{item.Symbol.Kind}  /  {uri.Segments[^1]}");
        // Cheap negative filter per document. A hash match still requires full symbol identity.
        var hashes = sorted.Select(item => item.Symbol.GetHashCode()).ToArray();
        Array.Sort(hashes);
        current = new(current.Documents.SetItem(uri, new(text, readOnly, sorted, labels, hashes)), current.Pending.Remove(uri));
    }

    /// <summary>Compose with local navigation. Only the owning workspace may apply a reviewed plan.</summary>
    public EditorLanguage Attach(Uri uri, EditorLanguage language, Func<string, bool> validName)
    {
        if (!current.Documents.ContainsKey(uri)) current = new(current.Documents, current.Pending.Add(uri));
        var provider = new ProjectProvider(this, uri, language, validName);
        return language with { Navigation = provider, Rename = provider };
    }

    /// <summary>Recheck on the owner thread immediately before the host commits an approved batch.</summary>
    public bool IsCurrent(RenamePreview preview) =>
        stamps.TryGetValue(preview, out var stamp) && ReferenceEquals(current.Stamp, stamp);

    private static SymbolId? At(State state, Uri uri, TextSnapshot text, int offset)
    {
        if (state.Documents.TryGetValue(uri, out var entry) && entry.Text == text)
            foreach (var item in entry.Items)
            {
                if (item.Span.Start > offset) break;
                if (item.Span.Contains(offset)) return item.Symbol;
            }
        return null;
    }

    private static IEnumerable<(DocumentLocation Location, bool Declaration)> Find(
        State state, SymbolId symbol, CancellationToken token)
    {
        int hash = symbol.GetHashCode();
        foreach (var (uri, entry) in state.Documents)
        {
            token.ThrowIfCancellationRequested();
            if (Array.BinarySearch(entry.Hashes, hash) < 0) continue;
            foreach (var item in entry.Items)
                if (item.Symbol == symbol) yield return (new(uri, entry.Text, item.Span), item.Declaration);
        }
    }

    private sealed class ProjectProvider(SymbolIndex index, Uri uri, EditorLanguage original, Func<string, bool> validName)
        : ISymbolNavigationProvider, IRenameProvider
    {
        public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken token)
            => GetTargetsAsync(snapshot, offset, SymbolQuery.All, token);

        public async ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset,
            SymbolQuery query, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var state = index.current;
            if (At(state, uri, snapshot, offset) is not { } symbol)
                return original.Navigation is not { } local ? null :
                    await local.GetTargetsAsync(snapshot, offset, query, token).ConfigureAwait(false);
            var found = Find(state, symbol, token).ToArray();
            if (index.current != state) return null;
            var definitions = found.Where(f => f.Declaration).ToArray();
            var target = definitions.Length == 1 ? definitions[0].Location : null;
            var uses = found.Where(f => !f.Declaration).Select(f => f.Location);
            return new(target?.Uri == uri ? target.Span : null, [.. uses.Where(u => u.Uri == uri).Select(u => u.Span)])
            {
                ExternalDefinition = target?.Uri == uri ? null : target,
                ExternalReferences = [.. uses.Where(u => u.Uri != uri)]
            };
        }

        public ValueTask<RenamePreview?> PreviewRenameAsync(TextSnapshot snapshot, int offset, string name,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var state = index.current;
            if (!state.Pending.IsEmpty || At(state, uri, snapshot, offset) is not { } symbol || !validName(name) ||
                Find(state, symbol with { Name = name }, token).Any()) return default;
            var found = Find(state, symbol, token).ToArray();
            if (found.Count(f => f.Declaration) != 1 || index.current != state ||
                found.Any(f => state.Documents[f.Location.Uri].ReadOnly)) return default;
            var changes = found.Select(f => f.Location).GroupBy(l => l.Uri).Select(g =>
                new RenameDocument(g.Key, g.First().Snapshot, [.. g.Select(l => new TextEdit(
                    l.Snapshot.GetPoint(l.Span.Start), l.Snapshot.GetPoint(l.Span.End), name))]));
            var preview = new RenamePreview([.. changes]);
            index.stamps.Add(preview, state.Stamp);
            return ValueTask.FromResult<RenamePreview?>(preview);
        }
    }
}
