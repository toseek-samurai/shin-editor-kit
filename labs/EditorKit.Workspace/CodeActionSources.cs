using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>Compose explicit data-only proposals in host priority order, without running commands.</summary>
public sealed class CodeActionSources(params ICodeActionProvider[] providers) : ICodeActionProvider
{
    private readonly ImmutableArray<ICodeActionProvider> sources = [.. providers];

    public async ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range,
        CancellationToken cancellationToken)
    {
        var choices = new List<QuickFix>();
        if (!EditorWorkspace.Editable(snapshot, range)) return [];
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var proposals = await source.GetActionsAsync(snapshot, range, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (proposals.IsDefaultOrEmpty) continue;
            foreach (var fix in proposals.Take(32))
                if (Add(choices, snapshot, fix)) return [.. choices];
        }
        return [.. choices];
    }

    /// <summary>The caller must revalidate the language and snapshot after awaiting, and again before applying.</summary>
    public static async Task<ImmutableArray<QuickFix>> CollectAsync(EditorLanguage language, LanguageAnalysis? report,
        TextSnapshot text, TextSpan range, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!EditorWorkspace.Editable(text, range)) return [];
        var choices = new List<QuickFix>();
        if (report != null)
            foreach (var diagnostic in report.Diagnostics)
            {
                var span = diagnostic.Span;
                if (!span.Fits(text.Length) || !(range.Length == 0
                    ? span.Contains(range.Start) || span.Start == range.Start
                    : span.Start < range.End && span.End > range.Start)) continue;
                if (Add(choices, text, diagnostic.Fix)) return [.. choices];
                if (!diagnostic.Alternatives.IsDefaultOrEmpty)
                    foreach (var fix in diagnostic.Alternatives)
                        if (Add(choices, text, fix)) return [.. choices];
            }
        if (language.CodeActions is { } provider)
        {
            var fixes = await provider.GetActionsAsync(text, range, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!fixes.IsDefaultOrEmpty)
                foreach (var fix in fixes.Take(32))
                    if (Add(choices, text, fix)) break;
        }
        return [.. choices];
    }

    private static bool Add(List<QuickFix> choices, TextSnapshot snapshot, QuickFix? fix)
    {
        if (fix == null || fix.Snapshot != snapshot || string.IsNullOrWhiteSpace(fix.Title) ||
            fix.Edits.IsDefaultOrEmpty || fix.Edits.Length > 128) return false;
        int lastStart = -1, lastEnd = -1, budget = 65536;
        var edits = fix.Edits.OrderBy(edit => edit.Start).ToArray();
        foreach (var edit in edits)
        {
            if (edit.Text == null || snapshot.Clamp(edit.Start) != edit.Start || snapshot.Clamp(edit.End) != edit.End) return false;
            int start = snapshot.GetOffset(edit.Start), end = snapshot.GetOffset(edit.End);
            if (end < start || start < lastEnd || start == lastStart || edit.Text.Length > budget - (end - start)) return false;
            budget -= end - start + edit.Text.Length;
            lastStart = start;
            lastEnd = end;
        }
        if (!choices.Any(existing => existing.Edits.AsSpan().SequenceEqual(edits)))
            choices.Add(new(fix.Title, snapshot, edits));
        return choices.Count == 12;
    }
}
