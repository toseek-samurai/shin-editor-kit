using EditorKit.Core;

namespace EditorKit.Shared;

// A single replacement between any two immutable revisions, even if the worker
// skipped edits or the host undid a batch. No event subscription or edit log.
internal readonly record struct SnapshotSplice(int Start, int OldEnd, int NewEnd)
{
    public static SnapshotSplice Between(TextSnapshot before, TextSnapshot after, CancellationToken token)
    {
        int limit = Math.Min(before.Length, after.Length);
        int prefix = 0, suffix = 0;
        Span<char> a = stackalloc char[1024];
        Span<char> b = stackalloc char[a.Length];
        while (prefix < limit)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(a.Length, limit - prefix);
            before.CopyTo(prefix, a[..size]);
            after.CopyTo(prefix, b[..size]);
            int count = a[..size].CommonPrefixLength(b[..size]);
            prefix += count;
            if (count != size) break;
        }
        while (suffix < limit - prefix)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(a.Length, limit - prefix - suffix);
            before.CopyTo(before.Length - suffix - size, a[..size]);
            after.CopyTo(after.Length - suffix - size, b[..size]);
            if (a[..size].SequenceEqual(b[..size])) suffix += size;
            else
            {
                for (int i = size - 1; i >= 0 && a[i] == b[i]; i--) suffix++;
                break;
            }
        }

        // Both protocols require whole Unicode scalars. LSP has no coordinate inside CRLF.
        if (SplitsPair(before, prefix) || SplitsPair(after, prefix)) prefix--;
        if (SplitsPair(before, before.Length - suffix) || SplitsPair(after, after.Length - suffix)) suffix--;
        return new(prefix, before.Length - suffix, after.Length - suffix);
    }

    private static bool SplitsPair(TextSnapshot text, int at)
    {
        if (at == 0 || at == text.Length) return false;
        Span<char> pair = stackalloc char[2];
        text.CopyTo(at - 1, pair);
        return pair is ['\r', '\n'] || char.IsSurrogatePair(pair[0], pair[1]);
    }
}
