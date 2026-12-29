using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EditorKit.Core;

/// <summary>Non-overlapping matches belonging to exactly one snapshot.</summary>
public sealed class SearchResults
{
    private readonly List<int> offsets = [];
    private List<int>? lengths;
    private int longest, total;

    private SearchResults(TextSnapshot snapshot, string query)
    {
        Snapshot = snapshot;
        Query = query;
    }

    /// <summary>The only revision to which these matches apply.</summary>
    public TextSnapshot Snapshot { get; }
    /// <summary>Literal search text or the pattern used by FindPattern.</summary>
    public string Query { get; }
    /// <summary>Number of non-overlapping matches.</summary>
    public int Count => offsets.Count;
    /// <summary>Absolute UTF-16 start of a zero-based match.</summary>
    public int OffsetAt(int index) => offsets[index];

    /// <summary>Length of a match in UTF-16 units.</summary>
    public int LengthAt(int index) => lengths is null ? Query.Length : lengths[index];

    /// <summary>First match touching or following a viewport's start, including a spanning match.</summary>
    public int FirstIntersecting(int offset)
    {
        int next = FirstAtOrAfter(offset);
        return next > 0 && offsets[next - 1] + LengthAt(next - 1) > offset ? next - 1 : next;
    }

    /// <summary>The half-open range of a zero-based match.</summary>
    public (TextPoint Start, TextPoint End) this[int index]
    {
        get
        {
            int start = offsets[index];
            return (Snapshot.GetPoint(start), Snapshot.GetPoint(start + LengthAt(index)));
        }
    }

    /// <summary>First matching index starting at or after the given offset, or Count.</summary>
    public int FirstAtOrAfter(int offset)
    {
        var index = offsets.BinarySearch(offset);
        return index >= 0 ? index : ~index;
    }

    /// <summary>Search a snapshot using ordinal comparison. May run on a worker. An empty query has no matches.</summary>
    public static SearchResults Find(TextSnapshot snapshot, string query, bool matchCase = false,
        bool wholeWord = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new SearchResults(snapshot, query);
        if (query.Length == 0 || query.Length > snapshot.Length) return results;

        // Each window owns the starts in its first block. Include context on either
        // side for word boundaries and matches split across chunks of the rope.
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int block = Math.Max(16_384, query.Length);
        int capacity = (int)Math.Min(snapshot.Length, (long)block + query.Length + 4);
        var rented = ArrayPool<char>.Shared.Rent(capacity);
        int boundaryLine = -1;
        int[] boundaries = [];
        try
        {
            int next = 0;
            while (next <= snapshot.Length - query.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int origin = Math.Max(0, next - 2);
                int limit = next + Math.Min(block, snapshot.Length - next);
                var window = rented.AsSpan(0, Math.Min(capacity, snapshot.Length - origin));
                snapshot.Root.CopyTo(origin, window);
                while (next < limit && next <= snapshot.Length - query.Length)
                {
                    int found = window[(next - origin)..].IndexOf(query.AsSpan(), comparison);
                    if (found < 0 || found >= limit - next)
                    {
                        next = limit;
                        break;
                    }
                    int start = next + found;
                    int end = start + query.Length;
                    if ((!wholeWord || !TouchesWord(window, start - origin, end - origin)) &&
                        IsBoundary(window, origin, start) && IsBoundary(window, origin, end))
                    {
                        results.offsets.Add(start);
                        next = end;
                    }
                    else next = start + 1;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented, clearArray: true);
        }
        return results;

        bool IsBoundary(ReadOnlySpan<char> window, int origin, int offset)
        {
            if (offset == 0 || offset == snapshot.Length) return true;
            int pos = offset - origin;
            char left = window[pos - 1], right = window[pos];
            if (char.IsAscii(left) && char.IsAscii(right)) return left != '\r' || right != '\n';
            var point = snapshot.GetPoint(offset);
            if (boundaryLine != point.Line)
            {
                boundaryLine = point.Line;
                boundaries = StringInfo.ParseCombiningCharacters(snapshot.GetLine(point.Line));
            }
            return point.Column == snapshot.GetLineLength(point.Line) ||
                   Array.BinarySearch(boundaries, point.Column) >= 0;
        }
    }

    /// <summary>Worker-side non-backtracking .NET regex. Skips empty matches and partial graphemes.
    /// Limited to 4 Mi UTF-16 units, 1,024 pattern units and 100,000 matches; replacements are literal.</summary>
    public static SearchResults FindPattern(TextSnapshot snapshot, string pattern, bool matchCase = false,
        bool wholeWord = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(pattern);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Length > 4 * 1024 * 1024 || pattern.Length > 1024)
            throw new ArgumentOutOfRangeException(nameof(pattern), "Pattern or document exceeds the search budget.");
        var results = new SearchResults(snapshot, pattern) { lengths = [] };
        if (pattern.Length == 0) return results;
        var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.Multiline;
        if (!matchCase) options |= RegexOptions.IgnoreCase;
        var regex = new Regex(pattern, options, TimeSpan.FromMilliseconds(250));
        var text = snapshot.GetText();
        int[]? boundaries = null;
        foreach (var hit in regex.EnumerateMatches(text))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = hit.Index, end = start + hit.Length;
            if (hit.Length == 0 || wholeWord && TouchesWord(text, start, end) ||
                !Boundary(start) || !Boundary(end)) continue;
            if (results.Count == 100_000) throw new InvalidOperationException("Too many matches.");
            results.offsets.Add(start);
            results.lengths.Add(hit.Length);
            results.longest = Math.Max(results.longest, hit.Length);
            results.total += hit.Length;
        }
        return results;

        bool Boundary(int position)
        {
            if (position == 0 || position == text.Length) return true;
            if (char.IsAscii(text[position - 1]) && char.IsAscii(text[position]))
                return text[position - 1] != '\r' || text[position] != '\n';
            boundaries ??= StringInfo.ParseCombiningCharacters(text);
            return Array.BinarySearch(boundaries, position) >= 0;
        }
    }

    private static bool TouchesWord(ReadOnlySpan<char> text, int start, int end)
    {
        Rune.DecodeLastFromUtf16(text[..start], out var left, out _);
        Rune.DecodeFromUtf16(text[end..], out var right, out _);
        return start > 0 && IsWord(left) || end < text.Length && IsWord(right);

        static bool IsWord(Rune r) => Rune.IsLetterOrDigit(r) || r.Value == '_' ||
            Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }

    /// <summary>Check the undo budget for one or all replacements before enabling the command.</summary>
    public bool FitsHistory(string replacement, bool all) =>
        (lengths is null ? (long)Query.Length * (all ? Count : 1) : all ? total : longest)
        + (long)replacement.Length * (all ? Count : 1) <= EditorDocument.HistoryCharacters;

    /// <summary>Replace a single match. Rejects stale, read-only or over-budget changes.</summary>
    public TextChange? Replace(EditorDocument document, int index, string replacement)
    {
        Validate(document, replacement, all: false);
        var (start, end) = this[index];
        return document.ApplyEdits(Snapshot, new TextEdit(start, end, replacement));
    }

    /// <summary>Replace all matches in one undoable transaction on the document writer.</summary>
    public TextChange? ReplaceAll(EditorDocument document, string replacement)
    {
        Validate(document, replacement, all: true);
        var edits = new TextEdit[Count];
        for (int i = 0; i < Count; i++)
        {
            var (start, end) = this[i];
            edits[i] = new(start, end, replacement);
        }
        return document.ApplyEdits(Snapshot, edits);
    }

    private void Validate(EditorDocument document, string replacement, bool all)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (document.IsReadOnly || document.Snapshot != Snapshot)
            throw new InvalidOperationException("The search no longer refers to the current editable document.");
        if (!FitsHistory(replacement, all))
            throw new InvalidOperationException("The replacement exceeds the undo budget.");
    }
}
