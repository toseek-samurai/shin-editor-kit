namespace EditorKit.Core;

public sealed partial class EditorDocument
{
    private TextChange.HistoryEntry? Top(bool reverse) =>
        reverse ? undo.Last?.Value : redo.TryPeek(out var entry) ? entry : null;

    private bool Ready(bool reverse) => Top(reverse) is { } head && (head.Group?.Ready(reverse) ?? true);

    private readonly record struct Prepared(EditorDocument Document, TextChange Change, TextChange.HistoryEntry Entry);

    // The workspace owns the writer thread. Preparation cannot call back into the host.
    internal static bool TryBatch((EditorDocument Buffer, RenameDocument Plan)[] batch)
    {
        if (batch.Length is 0 or > 128) return false;
        var seen = new HashSet<EditorDocument>();
        var prepared = new Prepared[batch.Length];
        var group = batch.Length == 1 ? null : new HistoryGroup(batch);
        int remaining = 8192, budget = HistoryCharacters;
        for (int i = 0; i < batch.Length; i++)
        {
            var (buffer, plan) = batch[i];
            if (!seen.Add(buffer) || plan.Edits.IsDefaultOrEmpty || plan.Edits.Length > remaining ||
                !buffer.TryPrepare(plan.Snapshot, plan.Edits.AsSpan(), out var change, out var replacements) ||
                change == null || change.Weight > budget) return false;
            remaining -= plan.Edits.Length;
            budget -= change.Weight;
            prepared[i] = new(buffer, change, new(change, replacements) { Group = group });
        }
        PublishBatch(prepared, reverse: null);
        return true;
    }

    // Install every revision and fence all participants before publishing any notification.
    // A failed observer cannot roll back changes already visible to other views.
    private static void PublishBatch(Prepared[] batch, bool? reverse)
    {
        List<Exception>? failures = null;
        try
        {
            foreach (var (doc, change, entry) in batch)
            {
                doc.publishing = true;
                if (reverse is { } direction) doc.MoveHistory(entry, direction);
                else doc.Record(entry);
                Volatile.Write(ref doc.current, change.After);
            }
            foreach (var (doc, change, _) in batch)
            {
                if (doc.Changed is not { } handlers) continue;
                foreach (Action<TextChange> notify in handlers.GetInvocationList())
                    try { notify(change); }
                    catch (Exception e) { (failures ??= []).Add(e); }
            }
        }
        finally { foreach (var item in batch) item.Document.publishing = false; }
        if (failures != null) throw new AggregateException("Batch committed; one or more observers failed.", failures);
    }

    internal void CloseHistoryGroups()
    {
        foreach (var entry in undo) entry.Group?.Close();
        foreach (var entry in redo) entry.Group?.Close();
    }

    // Do not retain the other documents through undo. A divergent, evicted or closed
    // peer is a history barrier: never undo just part of a shared transaction.
    internal sealed class HistoryGroup((EditorDocument Buffer, RenameDocument Plan)[] batch)
    {
        private readonly WeakReference<EditorDocument>[] peers =
            Array.ConvertAll(batch, pair => new WeakReference<EditorDocument>(pair.Buffer));
        private bool closed;

        internal void Close() => closed = true;

        internal bool Ready(bool reverse)
        {
            if (closed) return false;
            foreach (var peer in peers)
                if (!peer.TryGetTarget(out var doc) || doc.Top(reverse)?.Group != this) return false;
            return true;
        }

        internal TextPoint? Replay(EditorDocument owner, bool reverse)
        {
            if (closed) return null;
            var prepared = new Prepared[peers.Length];
            TextPoint? result = null;
            for (int i = 0; i < peers.Length; i++)
            {
                if (!peers[i].TryGetTarget(out var doc) || doc.publishing ||
                    doc.Top(reverse) is not { } entry || entry.Group != this) return null;
                var change = entry.Replay(doc.current, reverse);
                prepared[i] = new(doc, change, entry);
                if (doc == owner) result = change.NewEnd;
            }
            PublishBatch(prepared, reverse);
            return result;
        }
    }
}
