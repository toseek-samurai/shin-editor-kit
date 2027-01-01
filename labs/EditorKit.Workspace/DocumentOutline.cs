using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>Selection locates a name, extent covers the enclosing syntax in host UTF-16.</summary>
public sealed record DocumentSymbol(string Name, string Kind, TextSpan Selection, TextSpan Extent);

/// <summary>Published by a syntax provider for the exact analysis revision. Never starts another parse.</summary>
public interface IDocumentSymbols
{
    ImmutableArray<DocumentSymbol> GetSymbols(TextSnapshot snapshot);
}

/// <summary>Bounded view for a single analyzed revision. Moving the caret does not rerun a parser.</summary>
public sealed class DocumentOutline
{
    private const int MaxEntries = 512;
    private readonly int[] parent;
    public ImmutableArray<DocumentSymbol> Items { get; }
    public TextSnapshot Snapshot { get; }

    private DocumentOutline(TextSnapshot text, IEnumerable<DocumentSymbol> entries)
    {
        Snapshot = text;
        Items = [.. entries.Where(e => e.Extent.Fits(text.Length) && e.Selection.Fits(text.Length) &&
                e.Selection.Start >= e.Extent.Start && e.Selection.End <= e.Extent.End)
            .OrderBy(e => e.Extent.Start).ThenByDescending(e => e.Extent.End)
            .DistinctBy(e => (e.Selection, e.Name)).Take(MaxEntries)];
        parent = new int[Items.Length];
        int outer = -1;
        for (int i = 0; i < Items.Length; i++)
        {
            while (outer >= 0 && (Items[outer].Extent.End < Items[i].Extent.End ||
                   Items[outer].Extent == Items[i].Extent)) outer = parent[outer];
            parent[i] = outer;
            outer = i;
        }
    }

    /// <summary>Index of the nearest enclosing symbol or -1 for the document root.</summary>
    public int ScopeAt(int offset)
    {
        int lo = 0, hi = Items.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Items[mid].Extent.Start <= offset) lo = mid + 1;
            else hi = mid;
        }
        for (int i = lo - 1; i >= 0; i = parent[i])
        {
            var item = Items[i];
            if (item.Extent.Contains(offset) || item.Extent.End == offset &&
                (item.Kind == "language" || item.Selection.End == offset)) return i;
        }
        return -1;
    }

    public IReadOnlyList<DocumentSymbol> PathAt(int offset)
    {
        List<DocumentSymbol> path = [];
        for (int i = ScopeAt(offset); i >= 0; i = parent[i]) path.Add(Items[i]);
        path.Reverse();
        return path;
    }

    public ProjectHit[] Entries(string key)
    {
        var hits = new ProjectHit[Items.Length];
        for (int i = 0; i < Items.Length; i++)
        {
            var item = Items[i];
            int depth = 0;
            for (int p = parent[i]; p >= 0 && depth < 6; p = parent[p]) depth++;
            string detail = parent[i] < 0 ? item.Kind : $"{item.Kind}  /  {Items[parent[i]].Name}";
            hits[i] = new(key, item.Name, detail, Snapshot, item.Selection) { Depth = depth };
        }
        return hits;
    }

    public static DocumentOutline Create(TextSnapshot text, LanguageAnalysis analysis, string language,
        IEnumerable<DocumentSymbol>? declarations = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var entries = declarations?.Take(MaxEntries).ToList() ?? [];
        var scopes = analysis.Languages.Where(l => l.Span.Fits(text.Length)).Take(MaxEntries).ToArray();
        foreach (var scope in scopes)
            entries.Add(new(scope.Name, "language", new(scope.Span.Start, 0), scope.Span));
        if (text.Length > 262144 || entries.Count >= MaxEntries) return new(text, entries);

        // Use provider classifications, never scan comments or string contents for declarations.
        var folds = analysis.Folds.Where(f => f.FirstLine >= 0 && f.LastLine < text.LineCount && f.LastLine > f.FirstLine)
            .Take(MaxEntries).ToLookup(f => f.FirstLine);
        var root = language.ToLowerInvariant();
        var sql = new List<(string Label, TextSpan Name, int End)>();
        var tokens = analysis.Tokens;
        for (int i = 0; i < tokens.Length && entries.Count + sql.Count < MaxEntries; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var (span, kind, _) = tokens[i];
            if (kind is not (TokenKind.Keyword or TokenKind.Property or TokenKind.Type) ||
                span.Length is 0 or > 160 || !span.Fits(text.Length)) continue;
            var embedded = scopes.LastOrDefault(s => s.Span.Contains(span.Start));
            string lang = embedded.Name?.ToLowerInvariant() ?? root;
            var start = text.GetPoint(span.Start);
            string label = text.GetText(start, text.GetPoint(span.End));
            int boundary = embedded.Name == null ? text.Length : embedded.Span.End;
            if (kind == TokenKind.Keyword && lang is "sql" or "postgresql" or "clickhouse")
            {
                var word = label.ToUpperInvariant();
                if (word is "WITH" or "SELECT" or "FROM" or "JOIN" or "WHERE" or "GROUP" or "HAVING" or "ORDER" or
                    "LIMIT" or "OFFSET" or "UNION" or "INSERT" or "UPDATE" or "DELETE" or "RETURNING")
                    sql.Add((word, span, boundary));
                continue;
            }
            if (lang is "javascript" or "js" && kind == TokenKind.Keyword &&
                label is "function" or "class" or "const" or "let" or "var" && i + 1 < tokens.Length)
            {
                var name = tokens[i + 1];
                if (name.Kind is TokenKind.Variable or TokenKind.Function or TokenKind.Type &&
                    name.Span.Length is > 0 and <= 160 && name.Span.Fits(boundary) &&
                    name.Span.Start - span.End is >= 0 and <= 256 &&
                    string.IsNullOrWhiteSpace(text.GetText(text.GetPoint(span.End), text.GetPoint(name.Span.Start))))
                    Add(text.GetText(text.GetPoint(name.Span.Start), text.GetPoint(name.Span.End)), label, name.Span);
            }
            else if (lang == "css" && kind == TokenKind.Type) Add(label, "selector", span);
            else if (lang == "html" && kind == TokenKind.Keyword && start.Column > 0 &&
                     text.GetLineSlice(start.Line, start.Column - 1, 1) == "<") Add(label, "element", span);
            else if (lang is "json" or "{}" or "{ }" && kind == TokenKind.Property) Add(label.Trim('"'), "property", span);
            else if (lang is "sql" or "postgresql" or "clickhouse" && kind == TokenKind.Type)
                entries.Add(new(label, "source", span, span));

            void Add(string name, string category, TextSpan selection)
            {
                var last = folds[start.Line].Select(f => f.LastLine).DefaultIfEmpty(start.Line).Max();
                int end = Math.Min(boundary, text.GetOffset(new(last, text.GetLineLength(last))));
                entries.Add(new(name, category, selection, new(span.Start, Math.Max(span.Length, end - span.Start))));
            }
        }
        for (int i = 0; i < sql.Count; i++)
        {
            var (label, span, end) = sql[i];
            if (i + 1 < sql.Count) end = Math.Min(end, sql[i + 1].Name.Start);
            entries.Add(new(label, "clause", span, new(span.Start, end - span.Start)));
        }
        return new(text, entries);
    }
}
