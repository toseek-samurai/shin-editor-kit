using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>Capabilities scoped to one host context. Replace the instance to change context.</summary>
public sealed record EditorLanguage(ILanguageAnalyzer? Analyzer = null, ICompletionProvider? Completion = null)
{
    /// <summary>Optional call information for the current argument.</summary>
    public ISignatureHelpProvider? Signatures { get; init; }
    /// <summary>Optional source navigation inside this revision.</summary>
    public ISymbolNavigationProvider? Navigation { get; init; }
}

/// <summary>Display text and optional emphasis range within that text, not the document.</summary>
public sealed record SignatureHelp(string Label, TextSpan? ActiveParameter = null);

/// <summary>Resolve a call at a zero-based UTF-16 insertion point.</summary>
public interface ISignatureHelpProvider
{
    /// <summary>Return null if the call or its signature cannot be determined.</summary>
    ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken);
}

/// <summary>Source declaration and ordered uses in the requested snapshot. External declarations have no local target.</summary>
public sealed record SymbolTargets(TextSpan? Definition, ImmutableArray<TextSpan> References);

/// <summary>Resolve a symbol by identity rather than searching for equal words.</summary>
public interface ISymbolNavigationProvider
{
    /// <summary>Return null for ambiguous or unresolved symbols.</summary>
    ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken);
}

/// <summary>Produces revision-specific decorations and problems. Shared analyzers must support concurrent callers.</summary>
public interface ILanguageAnalyzer
{
    /// <summary>Read an immutable revision on a worker. Do not modify the document or access controls.</summary>
    ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>Optional source of ranked replacements. Explicit invocation works without a trigger.</summary>
public interface ICompletionProvider
{
    /// <summary>Called on the input thread. Keep this constant-time. Explicit requests bypass this check.</summary>
    bool IsTrigger(char typed) => false;
    /// <summary>Return candidates in display order. Honor cancellation and use the requested snapshot only.</summary>
    ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken);
}

/// <summary>Half-open UTF-16 range in a snapshot, or relative to the start of a snippet.</summary>
public readonly record struct TextSpan(int Start, int Length)
{
    /// <summary>Exclusive offset of the span.</summary>
    public int End => Start + Length;
    /// <summary>Whether this span lies entirely within a text of the supplied length.</summary>
    public bool Fits(int length) => Start >= 0 && Length >= 0 && Start <= length - Length;
    /// <summary>True for offsets inside this half-open span.</summary>
    public bool Contains(int offset) => offset >= Start && offset < End;

    internal bool IsEditableIn(TextSnapshot snapshot)
    {
        if (!Fits(snapshot.Length)) return false;
        var start = snapshot.GetPoint(Start);
        var end = snapshot.GetPoint(End);
        return snapshot.GetOffset(start) == Start && snapshot.GetOffset(end) == End &&
            snapshot.Clamp(start) == start && snapshot.Clamp(end) == end;
    }
}

/// <summary>Semantic roles mapped to colors by the view, not the provider.</summary>
public enum TokenKind
{
    /// <summary>Field or property name.</summary>
    Property,
    /// <summary>String literal.</summary>
    String,
    /// <summary>Numeric literal.</summary>
    Number,
    /// <summary>Reserved word.</summary>
    Keyword,
    /// <summary>Non-executable annotation.</summary>
    Comment,
    /// <summary>Named operation or function.</summary>
    Function,
    /// <summary>Type or catalog symbol.</summary>
    Type,
    /// <summary>Argument or formal parameter.</summary>
    Parameter,
    /// <summary>Local variable or field.</summary>
    Variable
}

/// <summary>Presentation priority of a problem. The host decides whether to block a save.</summary>
public enum DiagnosticSeverity
{
    /// <summary>Invalid input.</summary>
    Error,
    /// <summary>Potentially unintended input.</summary>
    Warning,
    /// <summary>Advisory notice, such as an analysis limit.</summary>
    Information
}

/// <summary>Theme-independent classification with optional plain-text documentation.</summary>
public readonly record struct SyntaxToken(TextSpan Span, TokenKind Kind, string? Hover = null);
/// <summary>A problem at an absolute span. Code is stable within the language; Message is for display.</summary>
public sealed record Diagnostic(TextSpan Span, string Message, DiagnosticSeverity Severity = DiagnosticSeverity.Error)
{
    /// <summary>Language-defined identifier; do not infer identity from localized messages.</summary>
    public string? Code { get; init; }
    /// <summary>Optional explicit action. Do not retain after a revision or context change.</summary>
    public QuickFix? Fix { get; init; }
}

/// <summary>A named, data-only correction for one revision. Never executes an extension callback.</summary>
public sealed class QuickFix(string title, TextSnapshot snapshot, params ReadOnlySpan<TextEdit> edits)
{
    /// <summary>Action label describing the intended correction.</summary>
    public string Title { get; } = title;
    /// <summary>Revision against which the replacements were prepared.</summary>
    public TextSnapshot Snapshot { get; } = snapshot;
    /// <summary>Proposed, non-overlapping edits in the original snapshot coordinates.</summary>
    public ImmutableArray<TextEdit> Edits { get; } = [.. edits];

    /// <summary>Commit all replacements as one undo step or reject without changing the document.</summary>
    public bool TryApply(EditorDocument document) => document.TryApplySuggestion(Snapshot, Edits.AsSpan());
}
/// <summary>Opening and closing logical lines, both of which stay visible when collapsed.</summary>
public readonly record struct FoldRange(int FirstLine, int LastLine);

/// <summary>Host insertion points belonging to an embedded language, including the end of the literal.</summary>
public readonly record struct LanguageSpan(TextSpan Span, string Name);

/// <summary>Tokens are ordered and non-overlapping. Folds retain their opening and closing lines.</summary>
public sealed record LanguageAnalysis
{
    /// <summary>Ordered, non-overlapping absolute spans. Empty leaves the line colorizer in control.</summary>
    public ImmutableArray<SyntaxToken> Tokens { get; init; } = [];
    /// <summary>Problems for the current revision. Return them in source order.</summary>
    public ImmutableArray<Diagnostic> Diagnostics { get; init; } = [];
    /// <summary>Foldable regions with at least one interior line.</summary>
    public ImmutableArray<FoldRange> Folds { get; init; } = [];
    /// <summary>Embedded scopes in outer-to-inner order. Interpolations are excluded.</summary>
    public ImmutableArray<LanguageSpan> Languages { get; init; } = [];

    /// <summary>Get the innermost embedded language at an insertion point, or null for the host.</summary>
    public string? LanguageAt(int offset)
    {
        for (int i = Languages.Length - 1; i >= 0; i--)
        {
            var (span, name) = Languages[i];
            if (span.Start <= offset && offset <= span.End) return name;
        }
        return null;
    }

    /// <summary>Index of the first token ending after offset, or the token count.</summary>
    public int FirstTokenAt(int offset)
    {
        int lo = 0, hi = Tokens.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Tokens[mid].Span.End <= offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>Find the first diagnostic at this offset, including a zero-width diagnostic at EOF.</summary>
    public Diagnostic? DiagnosticAt(int offset)
    {
        foreach (var diagnostic in Diagnostics)
            if (diagnostic.Span.Contains(offset) || diagnostic.Span.Start == offset)
                return diagnostic;
        return null;
    }

    /// <summary>Diagnostic text at the offset, otherwise token documentation or null.</summary>
    public string? HoverAt(int offset)
    {
        if (DiagnosticAt(offset) is { } problem) return problem.Message;
        int i = FirstTokenAt(offset);
        return i < Tokens.Length && Tokens[i].Span.Contains(offset) ? Tokens[i].Hover : null;
    }
}

/// <summary>Replacement in the requested revision; the optional editable stop is relative to InsertText.</summary>
public sealed record CompletionItem(string Label, TextSpan Replacement, string InsertText,
    string? Detail = null, string? Description = null, TextSpan? Placeholder = null);

/// <summary>The revision and absolute UTF-16 insertion position captured for one request.</summary>
public sealed record CompletionRequest(TextSnapshot Snapshot, int Offset)
{
    /// <summary>Replace only at the original caret and revision. Reject invalid editable stops, including CRLF splits.</summary>
    public bool TryApply(EditorSession view, CompletionItem item)
    {
        var doc = view.Document;
        var range = item.Replacement;
        if (doc.IsReadOnly || view.Selections.Length != 1 || view.HasSelection ||
            Snapshot != doc.Snapshot || Snapshot.GetOffset(view.Caret) != Offset ||
            !range.IsEditableIn(Snapshot) || Offset < range.Start || Offset > range.End ||
            item.Placeholder is { } stop && !stop.Fits(item.InsertText.Length))
            return false;

        var start = Snapshot.GetPoint(range.Start);
        var end = Snapshot.GetPoint(range.End);
        var selection = item.Placeholder ?? new TextSpan(item.InsertText.Length, 0);
        var absolute = new TextSpan(range.Start + selection.Start, selection.Length);
        if (!doc.TryApplySuggestion(Snapshot, [new(start, end, item.InsertText)], absolute)) return false;
        var after = doc.Snapshot;
        view.Select(after.GetPoint(range.Start + selection.Start, AnchorAffinity.After),
                    after.GetPoint(range.Start + selection.End, AnchorAffinity.After));
        return true;
    }
}
