using EditorKit.Core;
#if WINDOWS
using System.Windows;
namespace EditorKit.Wpf;
#else
using Avalonia;
namespace EditorKit.Avalonia;
#endif

public sealed partial class CodeEditor
{
    // Keep the origin in content coordinates while the viewport scrolls during capture.
    private (double X, int Row)? columnOrigin;

    /// <summary>Select a rectangular range in view-local coordinates using the shaped visual rows.
    /// Returns false when detached, composing or over the selection limit.</summary>
    public bool SelectRectangle(Point anchor, Point active)
    {
        if (visual.Count == 0 || IsComposing) return false;
        return SelectColumns((anchor.X - TextLeft, RowAt(anchor.Y)), active);
    }

    private bool SelectColumns((double X, int Row) origin, Point active)
    {
        if (session is null || origin.Row >= visual.Count) return false;
        int row = RowAt(active.Y);
        int first = Math.Min(row, origin.Row);
        int count = Math.Abs(row - origin.Row) + 1;
        if (count > EditorSession.MaximumSelections) return false;
        var ranges = new EditorSelection[count];
        for (int i = 0; i < count; i++)
            ranges[i] = new(Hit(first + i, origin.X), Hit(first + i, active.X - TextLeft));
        session.SetSelections(ranges, row - first);
        return true;
    }
}
