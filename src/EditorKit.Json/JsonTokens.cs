using System.Buffers;
using EditorKit.Core;

namespace EditorKit.Json;

// JSON strings cannot span lines. Recover at a newline so an unfinished quote
// does not swallow the next property. System.Text.Json owns syntax validation.
internal readonly record struct Lexeme(int Start, int End, char Kind)
{
    public TextSpan Span => new(Start, End - Start);
    public bool IsScalar => Kind is '"' or 'v';
    public Lexeme Shift(int delta) => new(Start + delta, End + delta, Kind);
}

internal sealed record JsonTokens(string Text, Lexeme[] Items, int ScalarCount)
{
    public const int MaxLength = 1 << 20;
    private const int MaxTokens = 131_072;

    public static JsonTokens? Scan(string text, JsonTokens? previous, CancellationToken cancellation)
    {
        if (previous is not null && previous.TryRescanLine(text, cancellation) is { } updated) return updated;
        // Working storage holds only positions and token kinds. Publishers own
        // an exact-size array, never an outstanding lease from the shared pool.
        var pool = ArrayPool<Lexeme>.Shared;
        var buffer = pool.Rent(Math.Min(text.Length, MaxTokens));
        try
        {
            int count = ScanInto(text, buffer, cancellation, out int scalarCount);
            return count < 0 ? null : new(text, buffer[..count], scalarCount);
        }
        finally { pool.Return(buffer); }
    }

    // Newlines reset every lexical state. Reuse a prefix and suffix only when
    // the text outside a single short line is identical. Structure is revalidated.
    private JsonTokens? TryRescanLine(string text, CancellationToken cancellation)
    {
        int shared = Text.AsSpan().CommonPrefixLength(text);
        if (shared == Text.Length && shared == text.Length) return this;
        int start = text.AsSpan(0, shared).LastIndexOfAny('\r', '\n') + 1;
        int length = text.AsSpan(start).IndexOfAny('\r', '\n');
        if (length < 0) length = text.Length - start;
        int shift = text.Length - Text.Length;
        int oldEnd = start + length - shift;
        if (length > 4096 || oldEnd < start || oldEnd - start > 4096 ||
            Text.AsSpan(start, oldEnd - start).ContainsAny('\r', '\n') ||
            !Text.AsSpan(oldEnd).SequenceEqual(text.AsSpan(start + length))) return null;

        var left = FirstAt(start);
        var right = FirstAt(oldEnd);
        var buffer = ArrayPool<Lexeme>.Shared.Rent(length);
        try
        {
            int count = ScanInto(text.AsSpan(start, length), buffer, cancellation, out int scalars);
            int total = Items.Length + count - (right - left);
            if (total > MaxTokens) return null;
            for (int i = 0; i < count; i++) buffer[i] = buffer[i].Shift(start);
            if (shift == 0 && Items.AsSpan(left, right - left).SequenceEqual(buffer.AsSpan(0, count)))
                return new(text, Items, ScalarCount);
            for (int i = left; i < right; i++)
                if (Items[i].IsScalar) scalars--;
            var result = new Lexeme[total];
            Items.AsSpan(0, left).CopyTo(result);
            buffer.AsSpan(0, count).CopyTo(result.AsSpan(left));
            int target = left + count;
            for (int i = right; i < Items.Length; i++) result[target++] = Items[i].Shift(shift);
            return new(text, result, ScalarCount + scalars);
        }
        finally { ArrayPool<Lexeme>.Shared.Return(buffer); }
    }

    private int FirstAt(int offset)
    {
        int low = 0, high = Items.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (Items[mid].Start < offset) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    private static int ScanInto(ReadOnlySpan<char> text, Span<Lexeme> tokens, CancellationToken cancellation, out int scalarCount)
    {
        scalarCount = 0;
        int count = 0;
        for (int i = 0; i < text.Length;)
        {
            if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            int start = i;
            char c = text[i++];
            if (c is ' ' or '\t' or '\r' or '\n') continue;
            if (count == MaxTokens) return -1;
            if (c == '"')
            {
                while (i < text.Length && text[i] is not ('\n' or '\r'))
                {
                    char next = text[i++];
                    if (next == '"') break;
                    if (next == '\\' && i < text.Length && text[i] is not ('\n' or '\r')) i++;
                }
            }
            else if (c is not ('{' or '}' or '[' or ']' or ':' or ','))
            {
                while (i < text.Length && !" \t\r\n{}[]:,\"".Contains(text[i])) i++;
                c = 'v';
            }
            tokens[count++] = new(start, i, c);
            if (c is '"' or 'v') scalarCount++;
        }
        cancellation.ThrowIfCancellationRequested();
        return count;
    }
}
