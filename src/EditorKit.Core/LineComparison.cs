using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>One pair of half-open logical line ranges. An insertion or deletion has one zero count.</summary>
public readonly record struct LineChange(int BeforeStart, int BeforeCount, int AfterStart, int AfterCount);

/// <summary>Compares two snapshots for side-by-side review, independently of their document histories.</summary>
public static class LineComparison
{
    /// <summary>
    /// Returns ordered change blocks, including changes to line terminators.
    /// Uses increasing unique anchors and trims equal edges between them, not a minimal edit script.
    /// Above 100,000 lines or 4 Mi UTF-16 units per side, returns one whole-document block
    /// for unequal text rather than building an unbounded line index.
    /// </summary>
    public static ImmutableArray<LineChange> Compare(TextSnapshot before, TextSnapshot after,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        cancellationToken.ThrowIfCancellationRequested();
        if (before.Root == after.Root) return [];
        if (Math.Max(before.LineCount, after.LineCount) > 100_000 || Math.Max(before.Length, after.Length) > 4 * 1024 * 1024)
            return EqualText(before, after, cancellationToken) ? [] : [new(0, before.LineCount, 0, after.LineCount)];

        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        int[] Intern(TextSnapshot snapshot)
        {
            var ids = new int[snapshot.LineCount];
            int start = 0;
            for (int i = 0; i < ids.Length; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var end = i + 1 == ids.Length ? snapshot.Length : snapshot.GetOffset(new(i + 1, 0));
                var text = snapshot.Root.Slice(start, end - start);
                if (!lines.TryGetValue(text, out var id)) lines.Add(text, id = lines.Count);
                ids[i] = id;
                start = end;
            }
            return ids;
        }

        var left = Intern(before);
        var right = Intern(after);
        var changes = ImmutableArray.CreateBuilder<LineChange>();
        int x = 0, y = 0;
        void Gap(int endX, int endY)
        {
            while (x < endX && y < endY && left[x] == right[y]) { x++; y++; }
            while (x < endX && y < endY && left[endX - 1] == right[endY - 1]) { endX--; endY--; }
            if (x < endX || y < endY) changes.Add(new(x, endX - x, y, endY - y));
        }

        var singleLeft = UniquePositions(left, lines.Count);
        var singleRight = UniquePositions(right, lines.Count);
        // Patience sorting: keep the earliest reachable right-side end for each chain length.
        var tails = new int[Math.Min(left.Length, right.Length)];
        var previous = new int[left.Length];
        int count = 0;
        for (int i = 0; i < left.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            int id = left[i], position = singleRight[id];
            if (singleLeft[id] != i || position < 0) continue;
            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (singleRight[left[tails[mid]]] < position) lo = mid + 1;
                else hi = mid;
            }
            previous[i] = lo == 0 ? -1 : tails[lo - 1];
            tails[lo] = i;
            if (lo == count) count++;
        }
        for (int i = count - 1; i > 0; i--) tails[i - 1] = previous[tails[i]];
        foreach (int i in tails.AsSpan(0, count))
        {
            int j = singleRight[left[i]];
            Gap(i, j);
            x = i + 1;
            y = j + 1;
        }
        Gap(left.Length, right.Length);
        return changes.ToImmutable();
    }

    private static int[] UniquePositions(int[] lines, int count)
    {
        var positions = new int[count];
        Array.Fill(positions, -1);
        for (int i = 0; i < lines.Length; i++)
        {
            int id = lines[i];
            positions[id] = positions[id] == -1 ? i : -2;
        }
        return positions;
    }

    private static bool EqualText(TextSnapshot a, TextSnapshot b, CancellationToken token)
    {
        if (a.Length != b.Length) return false;
        Span<char> left = stackalloc char[1024], right = stackalloc char[1024];
        for (int offset = 0; offset < a.Length;)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(left.Length, a.Length - offset);
            a.CopyTo(offset, left[..size]);
            b.CopyTo(offset, right[..size]);
            if (!left[..size].SequenceEqual(right[..size])) return false;
            offset += size;
        }
        return true;
    }
}
