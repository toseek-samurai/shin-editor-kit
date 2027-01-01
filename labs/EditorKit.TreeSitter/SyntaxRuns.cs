using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.Workspace;
using TreeSitter;

namespace EditorKit.TreeSitter;

internal readonly record struct SyntaxRun(int Start, int Length, int Line, ushort Type,
    int Token, int Fold, int Symbol, int Tokens = 0, int Folds = 0, int Symbols = 0);

// Tree-sitter reports structural changes, not necessarily renamed identifiers.
// Exclude both the text splice and the enclosing range of structural changes.
internal sealed class SyntaxRuns(SyntaxReport? previous, TextDelta? edit, IReadOnlyList<global::TreeSitter.Range>? changes,
    ImmutableArray<SyntaxToken>.Builder tokens,
    ImmutableArray<FoldRange>.Builder folds, ImmutableArray<DocumentSymbol>.Builder symbols)
{
    internal const int MaxSymbols = 512, MaxFolds = 2048;
    private readonly Dictionary<int, SyntaxRun> index = new(previous?.Runs.Count ?? 0);
    private readonly int from = Math.Min(edit?.NewStart ?? 0, changes is { Count: > 0 } ? changes[0].StartIndex : int.MaxValue);
    private readonly int to = Math.Max(edit is { } d ? d.NewStart + d.NewLength : 0,
        changes is { Count: > 0 } ? changes[^1].EndIndex : 0);
    private bool active;
    private SyntaxRun current;
    public int Reused { get; private set; }

    public bool Begin(Node node, int start, int end, TextSnapshot text)
    {
        Close();
        if (end - start < 20 || node.HasError || index.Count >= 2048) return false;
        int line = text.GetPoint(start).Line;
        if (folds.Count > 0 && folds[^1].FirstLine >= line) return false;
        active = true;
        current = new(start, end - start, line, node.TypeId,
            tokens.Count, folds.Count, symbols.Count);
        if (previous == null || start < to && end > from) return false;
        int shift = start >= to ? text.Length - previous.Text.Length : 0;
        if (!previous.Runs.TryGetValue(start - shift, out var old) ||
            old.Type != current.Type || old.Length != current.Length ||
            old.Symbol + old.Symbols == MaxSymbols && symbols.Count < old.Symbol ||
            old.Fold + old.Folds == MaxFolds && folds.Count < old.Fold) return false;

        Reused++;
        int rows = current.Line - old.Line;
        var colors = previous.Analysis.Tokens.AsSpan(old.Token, old.Tokens);
        if (shift == 0) tokens.AddRange(colors);
        else foreach (var t in colors) tokens.Add(t with { Span = Move(t.Span) });
        foreach (var f in previous.Analysis.Folds.AsSpan(old.Fold, Math.Min(old.Folds, MaxFolds - folds.Count)))
            folds.Add(new(f.FirstLine + rows, f.LastLine + rows));
        foreach (var s in previous.Symbols.AsSpan(old.Symbol, Math.Min(old.Symbols, MaxSymbols - symbols.Count)))
            symbols.Add(shift == 0 ? s : s with { Selection = Move(s.Selection), Extent = Move(s.Extent) });
        return true;

        TextSpan Move(TextSpan span) => new(span.Start + shift, span.Length);
    }

    public Dictionary<int, SyntaxRun> Finish()
    {
        Close();
        return index;
    }

    private void Close()
    {
        if (!active) return;
        index[current.Start] = current with { Tokens = tokens.Count - current.Token, Folds = folds.Count - current.Fold,
            Symbols = symbols.Count - current.Symbol };
        active = false;
    }
}
