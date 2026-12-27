using System.Buffers;
using System.Globalization;
using System.Text;

namespace EditorKit.Core;

/// <summary>Non-overlapping, literal matches belonging to exactly one snapshot.</summary>
public sealed class SearchResults
{
    private readonly List<int> offsets = [];

    private SearchResults(TextSnapshot snapshot, string query)
    {
        Snapshot = snapshot;
        Query = query;
    }

    /// <summary>The only revision to which these matches apply.</summary>
    public TextSnapshot Snapshot { get; }
    /// <summary>Literal search text, not a regular expression.</summary>
    public string Query { get; }
    /// <summary>Number of non-overlapping matches.</summary>
    public int Count => offsets.Count;
    /// <summary>Absolute UTF-16 start of a zero-based match.</summary>
    public int OffsetAt(int index) => offsets[index];

    /// <summary>The half-open range of a zero-based match.</summary>
    public (TextPoint Start, TextPoint End) this[int index]
    {
        get
        {
            int start = offsets[index];
            return (Snapshot.GetPoint(start), Snapshot.GetPoint(start + Query.Length));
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
        ((long)Query.Length + replacement.Length) * (all ? Count : 1) <= EditorDocument.HistoryCharacters;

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
