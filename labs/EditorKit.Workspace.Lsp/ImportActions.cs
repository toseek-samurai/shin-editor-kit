using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Workspace.Lsp;

/// <summary>Offer the import edits of an exact, already typed completion as a reviewable action.</summary>
internal sealed class ImportActions(ICompletionProvider completion) : ICodeActionProvider
{
    public async ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range,
        CancellationToken cancellationToken)
    {
        if (!range.Fits(snapshot.Length) || range.Length > 128) return [];
        var at = snapshot.GetPoint(range.Start);
        int left = Math.Max(0, at.Column - 129);
        int right = Math.Min(snapshot.GetLineLength(at.Line), at.Column + 129);
        var window = snapshot.GetLineSlice(at.Line, left, right - left);
        int start = at.Column - left, end = start;
        while (start > 0 && Identifier(window[start - 1])) start--;
        while (end < window.Length && Identifier(window[end])) end++;
        if (end - start is 0 or > 128 || char.IsDigit(window[start])) return [];
        var symbol = new TextSpan(range.Start - at.Column + left + start, end - start);
        if (range.Length != 0 && range != symbol) return [];
        var name = window[start..end];
        var choices = await completion.CompleteAsync(new(snapshot, symbol.End) { IsExplicit = true }, cancellationToken)
            .ConfigureAwait(false);
        var actions = ImmutableArray.CreateBuilder<QuickFix>();
        foreach (var item in choices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Never infer a module from a matching name. Require the server to
            // supply the unchanged primary identifier and the actual import.
            if (item.Label != name || item.InsertText != name || item.Replacement != symbol || item.Placeholder != null ||
                item.AdditionalEdits.IsDefaultOrEmpty || item.AdditionalEdits.Any(e => e.Start != e.End ||
                    string.IsNullOrWhiteSpace(e.Text) || snapshot.GetOffset(e.Start) >= symbol.Start)) continue;
            string title = item.Detail is { Length: > 0 } detail ? $"{name}: {detail}" : $"Import {name}";
            actions.Add(new(title, snapshot, item.AdditionalEdits.AsSpan()));
            if (actions.Count >= 6) break;
        }
        return actions.ToImmutable();
    }

    private static bool Identifier(char c) => char.IsLetterOrDigit(c) || c == '_';
}
