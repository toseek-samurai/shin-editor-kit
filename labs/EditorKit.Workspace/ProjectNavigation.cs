using EditorKit.Core;

namespace EditorKit.Workspace;

public readonly record struct ProjectPosition(string Key, TextPoint Caret);

/// <summary>One history per host scope. No document, undo stack or source snapshot is retained.</summary>
public sealed class ProjectHistory
{
    private readonly List<ProjectPosition> back = [], forward = [];
    public ProjectPosition? Back => back.Count == 0 ? null : back[^1];
    public ProjectPosition? Forward => forward.Count == 0 ? null : forward[^1];

    public void Record(ProjectPosition origin)
    {
        forward.Clear();
        Push(back, origin);
    }

    // Call only after the host successfully navigated. Failed opens must not eat history.
    public void Move(bool reverse, ProjectPosition origin)
    {
        var stack = reverse ? back : forward;
        if (stack.Count == 0) return;
        stack.RemoveAt(stack.Count - 1);
        Push(reverse ? forward : back, origin);
    }

    public void Clear()
    {
        back.Clear();
        forward.Clear();
    }

    private static void Push(List<ProjectPosition> stack, ProjectPosition point)
    {
        if (stack.Count > 0 && stack[^1] == point) return;
        if (stack.Count == 32) stack.RemoveAt(0);
        stack.Add(point);
    }
}

/// <summary>Key is an opaque host identity. A catalog hit may intentionally lack source.</summary>
public record ProjectHit(string Key, string Name, string Detail, TextSnapshot? Text = null, TextSpan? Span = null)
{
    public string? Excerpt { get; init; }
    public int Depth { get; init; }
    public DiagnosticSeverity? Severity { get; init; }
    public string? ShortName { get; init; }
    public bool IsError => Severity == DiagnosticSeverity.Error;
    public bool IsWarning => Severity == DiagnosticSeverity.Warning;
    public bool IsInformation => Severity == DiagnosticSeverity.Information;
    public string Caption => ShortName == null ? new string(' ', Depth * 3) + Label :
        Text != null && Span is { } point && point.Fits(Text.Length) ?
            $"{ShortName}  :{Text.GetPoint(point.Start).Line + 1}:{Text.GetPoint(point.Start).Column + 1}" : ShortName;
    public string Label => Text != null && Span is { } span && span.Fits(Text.Length)
        ? $"{Name}  :{Text.GetPoint(span.Start).Line + 1}" : Name;
}

public enum ProjectAction { Search, Uses, UsedBy, Peek, References, Structure, Documentation, Problems }

public static class ProjectSearch
{
    public static ProjectHit[] Filter(IEnumerable<ProjectHit> rows, string query, int limit = 80)
    {
        var ranking = new Ranking<ProjectHit>(query, limit);
        foreach (var row in rows)
            if (ranking.Add(row, row.Name, row.Detail, row.Severity)) break;
        return ranking.Results();
    }

    // Evict the worst result first. Ties keep source order, including duplicate labels.
    private readonly record struct Rank(int Score, string Name, int Order) : IComparable<Rank>
    {
        public int CompareTo(Rank other)
        {
            int byScore = other.Score.CompareTo(Score);
            if (byScore != 0) return byScore;
            int byName = StringComparer.OrdinalIgnoreCase.Compare(other.Name, Name);
            return byName != 0 ? byName : other.Order.CompareTo(Order);
        }
    }

    internal sealed class Ranking<T>
    {
        private readonly int limit;
        private readonly string[] parts;
        private readonly PriorityQueue<T, Rank> best = new();
        private int order;

        public Ranking(string query, int limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            this.limit = limit;
            parts = query.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }

        public bool Add(T item, string name, string detail, DiagnosticSeverity? severity = null)
        {
            int score = Score(name, detail, severity, parts);
            if (score < 0) return false;
            var rank = new Rank(score, parts.Length == 0 ? "" : name, order++);
            if (best.Count < limit) best.Enqueue(item, rank);
            else best.EnqueueDequeue(item, rank);
            return parts.Length == 0 && best.Count == limit;
        }

        public T[] Results()
        {
            var rows = new T[best.Count];
            for (int i = rows.Length - 1; i >= 0; i--) rows[i] = best.Dequeue();
            return rows;
        }
    }

    private static int Score(string name, string detail, DiagnosticSeverity? level, string[] parts)
    {
        int score = 0;
        foreach (var part in parts)
        {
            int index = name.IndexOf(part, StringComparison.OrdinalIgnoreCase);
            if (index == 0 && name.Length == part.Length) continue;
            if (index == 0) score += 1;
            else if (index > 0) score += 4;
            else if (detail.Contains(part, StringComparison.OrdinalIgnoreCase)) score += 8;
            else if (level is { } severity && severity.ToString().StartsWith(part, StringComparison.OrdinalIgnoreCase)) score += 8;
            else if (name.Length <= part.Length) return -1;
            else
            {
                int matched = 0;
                foreach (char c in name)
                    if ((c == part[matched] || char.ToUpperInvariant(c) == char.ToUpperInvariant(part[matched])) &&
                        ++matched == part.Length) break;
                if (matched != part.Length) return -1;
                score += 12;
            }
        }
        return score;
    }

    /// <summary>Semantic navigation only. No textual fallback for a missing declaration.</summary>
    public static async Task<ProjectHit[]> SymbolsAsync(ProjectAction action, string key, string name, EditorLanguage? language,
        TextSnapshot text, TextPoint caret, CancellationToken token)
    {
        if (language?.Navigation is not { } provider || action is not (ProjectAction.Peek or ProjectAction.References))
            return [];
        bool peek = action == ProjectAction.Peek;
        var symbols = await provider.GetTargetsAsync(text, text.GetOffset(caret),
            peek ? SymbolQuery.Definition : SymbolQuery.References, token).ConfigureAwait(false);
        if (symbols == null) return [];
        token.ThrowIfCancellationRequested();
        var hits = new List<ProjectHit>();
        void Add(string id, string document, TextSnapshot snapshot, TextSpan span)
        {
            if (!span.Fits(snapshot.Length)) return;
            var point = snapshot.GetPoint(span.Start);
            var label = snapshot.GetLineSlice(point.Line, 0, Math.Min(120, snapshot.GetLineLength(point.Line))).Trim();
            hits.Add(new(id, document, label, snapshot, span));
        }
        void External(DocumentLocation loc) => Add(loc.Uri.AbsoluteUri, loc.Uri.Segments[^1], loc.Snapshot, loc.Span);
        if (peek)
        {
            if (symbols.Definition is { } local) Add(key, name, text, local);
            else if (symbols.ExternalDefinition is { } other) External(other);
        }
        else
        {
            foreach (var reference in symbols.References.Distinct())
                if (reference != symbols.Definition) Add(key, name, text, reference);
            foreach (var reference in symbols.ExternalReferences.Distinct())
                if (reference != symbols.ExternalDefinition) External(reference);
        }
        return [.. hits];
    }
}
