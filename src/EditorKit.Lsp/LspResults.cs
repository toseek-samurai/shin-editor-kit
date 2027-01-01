using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Lsp;

internal static partial class LspResults
{
    internal const int MaxFolds = 2048;

    internal static ImmutableArray<FoldRange> Folds(TextSnapshot snapshot, JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Array) return [];
        var candidates = new List<FoldRange>();
        foreach (var item in reply.EnumerateArray().Take(MaxFolds))
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("startLine", out var start) || start.ValueKind != JsonValueKind.Number ||
                !item.TryGetProperty("endLine", out var end) || end.ValueKind != JsonValueKind.Number ||
                !start.TryGetInt32(out int first) || !end.TryGetInt32(out int last) ||
                first < 0 || last <= first || last >= snapshot.LineCount || last - first < 2) continue;
            candidates.Add(new(first, last));
        }

        var folds = ImmutableArray.CreateBuilder<FoldRange>();
        var outer = new Stack<int>();
        foreach (var fold in candidates.OrderBy(f => f.FirstLine).ThenByDescending(f => f.LastLine))
        {
            if (folds.Count > 0 && folds[^1].FirstLine == fold.FirstLine) continue;
            while (outer.Count > 0 && outer.Peek() <= fold.FirstLine) outer.Pop();
            if (outer.Count > 0 && fold.LastLine > outer.Peek()) continue;
            outer.Push(fold.LastLine);
            folds.Add(fold);
        }
        return folds.ToImmutable();
    }

    internal static readonly string[] TokenTypes =
    [
        "namespace", "type", "class", "enum", "interface", "struct", "typeParameter", "parameter",
        "variable", "property", "enumMember", "function", "method", "macro", "keyword", "comment", "string", "number"
    ];

    public static string? String(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static bool Point(TextSnapshot snapshot, JsonElement value, out TextPoint point)
    {
        point = default;
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("line", out var l) || l.ValueKind != JsonValueKind.Number ||
            !l.TryGetInt32(out var line) || (uint)line >= snapshot.LineCount ||
            !value.TryGetProperty("character", out var c) || c.ValueKind != JsonValueKind.Number ||
            !c.TryGetInt32(out var column) || (uint)column > snapshot.GetLineLength(line)) return false;
        point = new(line, column);
        return snapshot.Clamp(point) == point;
    }

    internal static TextSpan? Range(TextSnapshot snapshot, JsonElement range)
    {
        if (range.ValueKind != JsonValueKind.Object ||
            !range.TryGetProperty("start", out var s) || !Point(snapshot, s, out var start) ||
            !range.TryGetProperty("end", out var e) || !Point(snapshot, e, out var end) ||
            end.CompareTo(start) < 0) return null;
        int from = snapshot.GetOffset(start);
        return new(from, snapshot.GetOffset(end) - from);
    }

    internal static ImmutableArray<SyntaxToken> Tokens(TextSnapshot snapshot, JsonElement reply, string[] legend,
        CancellationToken token)
    {
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 50_000 * 5 ||
            data.GetArrayLength() % 5 != 0) return [];
        var tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
        int line = 0, column = 0, previousEnd = 0;
        var it = data.EnumerateArray();
        while (it.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            int delta = it.Current.GetInt32(), relative = Next(), length = Next(), type = Next();
            _ = Next(); // Modifiers are not advertised.
            if (delta < 0 || delta >= snapshot.LineCount - line || relative < 0 || length <= 0 ||
                (uint)type >= legend.Length) return [];
            line += delta;
            if (delta != 0) column = 0;
            int width = snapshot.GetLineLength(line);
            if (relative > width - column) return [];
            column += relative;
            if (length > width - column) return [];
            int start = snapshot.GetOffset(new(line, column));
            if (start < previousEnd) return [];
            previousEnd = start + length;
            TokenKind? kind = legend[type] switch
            {
                "class" or "type" or "enum" or "typeParameter" or "struct" or "interface" or "namespace" => TokenKind.Type,
                "function" or "method" or "macro" => TokenKind.Function,
                "property" or "enumMember" => TokenKind.Property,
                "variable" => TokenKind.Variable, "parameter" => TokenKind.Parameter,
                "comment" => TokenKind.Comment, "keyword" => TokenKind.Keyword,
                "number" => TokenKind.Number, "string" => TokenKind.String,
                _ => null
            };
            if (kind.HasValue) tokens.Add(new(new(start, length), kind.Value));
        }
        return tokens.ToImmutable();

        int Next()
        {
            it.MoveNext();
            return it.Current.GetInt32();
        }
    }

    internal static ImmutableArray<CompletionItem> Completions(CompletionRequest request, JsonElement reply, bool allowEdits)
    {
        if (reply.ValueKind == JsonValueKind.Object)
        {
            if (reply.TryGetProperty("itemDefaults", out _) || !reply.TryGetProperty("items", out var items)) return [];
            reply = items;
        }
        if (reply.ValueKind != JsonValueKind.Array) return [];
        var results = ImmutableArray.CreateBuilder<CompletionItem>();
        var point = request.Snapshot.GetPoint(request.Offset);
        int width = Math.Min(point.Column, 256);
        var prefix = request.Snapshot.GetLineSlice(point.Line, point.Column - width, width);
        int start = width;
        while (start > 0 && (char.IsLetterOrDigit(prefix[start - 1]) || prefix[start - 1] == '_')) start--;
        var fallback = new TextSpan(request.Offset - width + start, width - start);
        foreach (var item in reply.EnumerateArray().Take(512))
        {
            if (item.String("label") is not { Length: > 0 and <= 256 } label ||
                item.TryGetProperty("command", out _)) continue;
            int format = 1;
            if (item.TryGetProperty("insertTextFormat", out var style) &&
                (style.ValueKind != JsonValueKind.Number || !style.TryGetInt32(out format) ||
                 format != 1 && !(allowEdits && format == 2))) continue;
            var range = fallback;
            string? text = item.String("insertText") ?? label;
            if (item.TryGetProperty("textEdit", out var edit))
            {
                if (edit.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("range", out var r) ||
                    Range(request.Snapshot, r) is not { } span || span.Start > request.Offset ||
                    span.End < request.Offset) continue;
                range = span;
                text = edit.String("newText");
            }
            if (text is not { Length: > 0 and <= 4096 }) continue;
            string? detail = item.String("detail") is { Length: <= 256 } d ? d : null;
            if (item.TryGetProperty("labelDetails", out var details) &&
                details.String("description") is { Length: > 0 and <= 128 } origin && !origin.Any(char.IsControl))
                detail = string.IsNullOrEmpty(detail) ? origin : $"{detail} / {origin}";
            var proposal = new CompletionItem(label.Trim(), range, text, detail);
            if (format == 2)
            {
                if (Snippet(proposal) is not { } parsed) continue;
                proposal = parsed;
            }
            if (item.TryGetProperty("additionalTextEdits", out var extras))
            {
                if (!allowEdits || Edits(request.Snapshot, extras, range) is not { IsDefault: false } edits) continue;
                proposal = proposal with { AdditionalEdits = edits };
            }
            results.Add(proposal);
            if (results.Count == 100) break;
        }
        return results.ToImmutable();
    }

    internal static SignatureHelp? Signature(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("signatures", out var signatures) ||
            signatures.ValueKind != JsonValueKind.Array || signatures.GetArrayLength() == 0) return null;
        int active = reply.TryGetProperty("activeSignature", out var index) ? index.GetInt32() : 0;
        var signature = signatures[(uint)active < signatures.GetArrayLength() ? active : 0];
        if (signature.String("label") is not { Length: > 0 and <= 2048 } label) return null;
        if (!signature.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array ||
            !(signature.TryGetProperty("activeParameter", out var arg) || reply.TryGetProperty("activeParameter", out arg)) ||
            arg.ValueKind != JsonValueKind.Number || (uint)arg.GetInt32() >= parameters.GetArrayLength())
            return new(label);
        var part = parameters[arg.GetInt32()].GetProperty("label");
        if (part.ValueKind == JsonValueKind.Array && part.GetArrayLength() == 2)
        {
            int begin = part[0].GetInt32(), end = part[1].GetInt32();
            if (begin >= 0 && end > begin && end <= label.Length) return new(label, new(begin, end - begin));
        }
        if (part.ValueKind == JsonValueKind.String && part.GetString() is { Length: > 0 } name)
        {
            int first = label.IndexOf(name, StringComparison.Ordinal);
            if (first >= 0 && first == label.LastIndexOf(name, StringComparison.Ordinal))
                return new(label, new(first, name.Length));
        }
        return new(label);
    }
}
