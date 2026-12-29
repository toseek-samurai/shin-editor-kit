using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Lsp;

internal static partial class LspResults
{
    // Deliberately reject variables, mirrors, choices and transforms rather than inserting their syntax.
    private static CompletionItem? Snippet(CompletionItem item)
    {
        var text = item.InsertText;
        var output = new StringBuilder(text.Length);
        var stops = ImmutableArray.CreateBuilder<TextSpan>();
        int previous = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                if (++i == text.Length || text[i] is not ('\\' or '$' or '}')) return null;
                output.Append(text[i]);
                continue;
            }
            if (text[i] != '$') { output.Append(text[i]); continue; }
            if (++i == text.Length || stops.Count == 64) return null;
            bool braced = text[i] == '{';
            if (braced) i++;
            int number = i, start = output.Length;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            if (!int.TryParse(text.AsSpan(number, i - number), out int id) || (id != 0 && id <= previous) ||
                previous == int.MaxValue || stops.Count != 0 && stops[^1].Start == start) return null;
            previous = id == 0 ? int.MaxValue : id;
            if (braced)
            {
                if (i < text.Length && text[i] == ':')
                {
                    int end = text.IndexOf('}', ++i);
                    if (end < 0 || text.AsSpan(i, end - i).ContainsAny('$', '{', '\\')) return null;
                    output.Append(text, i, end - i);
                    i = end;
                }
                if (i == text.Length || text[i] != '}') return null;
            }
            else i--;
            stops.Add(new(start, output.Length - start));
        }
        if (stops.Count == 0 || output.Length == 0) return null;
        if (previous != int.MaxValue && stops.Count < 64 && stops[^1].Start != output.Length)
            stops.Add(new(output.Length, 0));
        return item with { InsertText = output.ToString(), Placeholder = stops[0], AdditionalStops = stops.ToImmutable().RemoveAt(0) };
    }

    private static ImmutableArray<TextEdit> Edits(TextSnapshot snapshot, JsonElement array, TextSpan? primary = null)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 64) return default;
        var edits = ImmutableArray.CreateBuilder<TextEdit>();
        var spans = new List<TextSpan>();
        if (primary is { } span) spans.Add(span);
        int remaining = 65_536;
        foreach (var edit in array.EnumerateArray())
        {
            if (edit.ValueKind != JsonValueKind.Object || edit.TryGetProperty("annotationId", out _) ||
                edit.String("newText") is not { } text || !edit.TryGetProperty("range", out var raw) ||
                Range(snapshot, raw) is not { } range || text.Length > remaining ||
                spans.Any(s => range.Start == s.Start || range.Start < s.End && range.End > s.Start)) return default;
            spans.Add(range);
            remaining -= text.Length;
            edits.Add(new(snapshot.GetPoint(range.Start), snapshot.GetPoint(range.End), text));
        }
        return edits.ToImmutable();
    }

    public static ImmutableArray<QuickFix> Actions(TextSnapshot snapshot, Uri uri, JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array) return [];
        var proposals = ImmutableArray.CreateBuilder<QuickFix>();
        foreach (var item in result.EnumerateArray().Take(64))
        {
            if (item.String("title") is not { Length: > 0 and <= 256 } title ||
                item.String("kind") is not "quickfix" || item.TryGetProperty("command", out _) ||
                item.TryGetProperty("disabled", out _) || !item.TryGetProperty("edit", out var edit) ||
                edit.ValueKind != JsonValueKind.Object || edit.TryGetProperty("documentChanges", out _) ||
                edit.TryGetProperty("changeAnnotations", out _) || !edit.TryGetProperty("changes", out var changes) ||
                changes.ValueKind != JsonValueKind.Object || changes.EnumerateObject().Count() != 1 ||
                !changes.TryGetProperty(uri.AbsoluteUri, out var array)) continue;
            var batch = Edits(snapshot, array);
            if (!batch.IsDefaultOrEmpty) proposals.Add(new QuickFix(title, snapshot, batch.AsSpan()));
            if (proposals.Count == 6) break;
        }
        return proposals.ToImmutable();
    }
}
