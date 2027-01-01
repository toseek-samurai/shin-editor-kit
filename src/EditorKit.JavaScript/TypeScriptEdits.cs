using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.JavaScript;

internal sealed class TypeScriptEdits(TypeScriptBody body) : IRenameProvider, ICodeActionProvider
{
    // Not a filesystem location. The bound provider is valid for this local body only.
    internal Uri Identity { get; } = new($"editor://body/{Guid.NewGuid():N}");

    public async ValueTask<RenamePreview?> PreviewRenameAsync(TextSnapshot snapshot, int offset, string newName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newName) || newName.Length > 128) return null;
        var rows = await body.Request("rename", snapshot, offset, cancellationToken, newName).ConfigureAwait(false);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is 0 or > 2048) return null;
        var edits = ImmutableArray.CreateBuilder<TextEdit>();
        foreach (var row in rows.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadEdit(snapshot, row, 1) is not { } edit) return null;
            edits.Add(edit);
        }
        return new([new(Identity, snapshot, [.. edits.OrderBy(edit => edit.Start)])]);
    }

    public async ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range,
        CancellationToken cancellationToken)
    {
        if (!range.Fits(snapshot.Length)) return [];
        var rows = await body.Request("actions", snapshot, range.Start, cancellationToken, length: range.Length)
            .ConfigureAwait(false);
        return Actions(snapshot, rows, cancellationToken);
    }

    internal static ImmutableArray<QuickFix> Actions(TextSnapshot snapshot, JsonElement rows, CancellationToken token)
    {
        if (rows.ValueKind != JsonValueKind.Array) return [];
        var fixes = ImmutableArray.CreateBuilder<QuickFix>();
        foreach (var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var edits = new List<TextEdit>();
            foreach (var part in row[1].EnumerateArray())
            {
                if (ReadEdit(snapshot, part, 0) is not { } edit) return [];
                edits.Add(edit);
            }
            if (edits.Count > 0) fixes.Add(new(row[0].GetString()!, snapshot, edits.ToArray()));
        }
        return fixes.ToImmutable();
    }

    private static TextEdit? ReadEdit(TextSnapshot text, JsonElement row, int index)
    {
        var span = new TextSpan(row[index].GetInt32(), row[index + 1].GetInt32());
        if (!span.Fits(text.Length)) return null;
        var start = text.GetPoint(span.Start);
        var end = text.GetPoint(span.End);
        if (text.GetOffset(start) != span.Start || text.GetOffset(end) != span.End ||
            text.Clamp(start) != start || text.Clamp(end) != end) return null;
        return new(start, end, row[index + 2].GetString()!);
    }
}
