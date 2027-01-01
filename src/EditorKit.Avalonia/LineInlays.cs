using System.Text;
using EditorKit.Core;

namespace EditorKit.Avalonia;

// Display-only insertions. Anchors and all ranges exposed to the host remain in source UTF-16.
internal sealed class LineInlays
{
    internal readonly record struct Label(int Column, string Text);
    internal readonly List<Label> Labels = [];
    internal int Width { get; private set; }

    internal static Dictionary<int, LineInlays> Group(EditorDocument doc, IEnumerable<(int Offset, string Text)> hints)
    {
        var lines = new Dictionary<int, LineInlays>();
        var snapshot = doc.Snapshot;
        foreach (var (offset, text) in hints.Take(256).OrderBy(h => h.Offset))
        {
            if ((uint)offset > snapshot.Length || text.Length is 0 or > 48 || text.Any(char.IsControl)) continue;
            var point = snapshot.GetPoint(offset);
            if (doc.GetLineLength(point.Line) > 4096 || doc.Clamp(point) != point || snapshot.GetOffset(point) != offset) continue;
            if (!lines.TryGetValue(point.Line, out var row)) lines[point.Line] = row = new();
            if (row.Labels.Count >= 6 || row.Labels.Count > 0 && row.Labels[^1].Column == point.Column) continue;
            row.Labels.Add(new(point.Column, text));
            row.Width += text.Length;
        }
        return lines;
    }

    internal string Project(string source)
    {
        var output = new StringBuilder(source.Length + Width);
        int at = 0;
        foreach (var label in Labels)
        {
            output.Append(source, at, label.Column - at).Append(label.Text);
            at = label.Column;
        }
        return output.Append(source, at, source.Length - at).ToString();
    }

    internal int Display(int column)
    {
        int at = column;
        foreach (var label in Labels)
        {
            if (label.Column > column) break;
            at += label.Text.Length;
        }
        return at;
    }

    internal int Source(int display)
    {
        foreach (var label in Labels)
        {
            if (display < label.Column) break;
            display -= label.Text.Length;
            if (display <= label.Column) return label.Column;
        }
        return display;
    }

    internal IEnumerable<(int At, int Length)> Ranges(int from, int to)
    {
        int shift = 0;
        foreach (var label in Labels)
        {
            if (label.Column >= to) break;
            if (label.Column > from)
            {
                yield return (from + shift, label.Column - from);
                from = label.Column;
            }
            shift += label.Text.Length;
        }
        if (from < to) yield return (from + shift, to - from);
    }
}
