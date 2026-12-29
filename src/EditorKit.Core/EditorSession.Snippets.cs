namespace EditorKit.Core;

public sealed partial class EditorSession
{
    private TextSpan[]? snippet;
    private int stopIndex;
    private bool typing;

    internal void BeginSnippet(TextSpan[] stops)
    {
        EndSnippet();
        SelectStop(stops[0]);
        if (stops.Length > 1) snippet = stops;
    }

    /// <summary>Whether this view is still editing a field of a multi-stop completion.</summary>
    public bool HasSnippet => snippet is not null;

    /// <summary>Leave the current snippet without modifying the text.</summary>
    public void EndSnippet()
    {
        snippet = null;
        stopIndex = 0;
    }

    /// <summary>Move through completion fields. Tab after the last field exits; Shift+Tab at the first stays there.</summary>
    public bool MoveSnippet(bool backwards = false)
    {
        if (snippet is not { } stops) return false;
        int next = Math.Max(0, stopIndex + (backwards ? -1 : 1));
        if (next == stops.Length)
        {
            var end = stops[stopIndex].End;
            EndSnippet();
            MoveTo(Document.Snapshot.GetPoint(end));
            return true;
        }
        stopIndex = next;
        SelectStop(stops[next]);
        return true;
    }

    private void SelectStop(TextSpan stop)
    {
        var snapshot = Document.Snapshot;
        Select(snapshot.GetPoint(stop.Start), snapshot.GetPoint(stop.End));
    }

    private void CheckStop()
    {
        if (snippet is not { } stops) return;
        var current = stops[stopIndex];
        if (Selections.Length != 1 || Document.Snapshot.GetOffset(Start) < current.Start ||
            Document.Snapshot.GetOffset(End) > current.End) EndSnippet();
    }

    private void UpdateSnippet(TextChange change)
    {
        if (snippet is not { } stops) return;
        if (!typing || change.Deltas.Length != 1) { EndSnippet(); return; }
        var edit = change.Deltas[0];
        var field = stops[stopIndex];
        if (edit.OldStart < field.Start || edit.OldStart + edit.OldLength > field.End)
        {
            EndSnippet();
            return;
        }
        int delta = edit.NewLength - edit.OldLength;
        stops[stopIndex] = new(field.Start, field.Length + delta);
        for (int i = stopIndex + 1; i < stops.Length; i++)
            stops[i] = new(stops[i].Start + delta, stops[i].Length);
        for (int i = stopIndex; i < stops.Length; i++)
            if (!stops[i].IsEditableIn(change.After)) { EndSnippet(); break; }
    }
}
