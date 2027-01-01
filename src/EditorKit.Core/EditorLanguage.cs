using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>Capabilities scoped to one host context. Replace the instance to change context.</summary>
public sealed record EditorLanguage(ILanguageAnalyzer? Analyzer = null, ICompletionProvider? Completion = null)
{
    /// <summary>Optional host findings for one exact snapshot. Desktop views combine these with
    /// provider diagnostics, including late reports. Replace the language to update or clear them.</summary>
    public DiagnosticIndex? AdditionalDiagnostics { get; init; }

    /// <summary>Index a provider report for display, ignoring unrelated host revisions.
    /// Provider entries take precedence for duplicate messages at the same offset.</summary>
    public DiagnosticIndex? IndexDiagnostics(TextSnapshot snapshot, ImmutableArray<Diagnostic> diagnostics,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (AdditionalDiagnostics is { Items.Length: > 0 } extra && extra.Snapshot == snapshot)
        {
            if (diagnostics.IsDefaultOrEmpty) return extra;
            diagnostics = [.. diagnostics.Concat(extra.Items).Where(d => d != null)
                .DistinctBy(d => (d.Span.Start, d.Message, d.Severity))];
        }
        return diagnostics.IsDefaultOrEmpty ? null : new DiagnosticIndex(snapshot, diagnostics, cancellationToken);
    }

    /// <summary>On-demand alternatives for the active range.</summary>
    public ICodeActionProvider? CodeActions { get; init; }
    /// <summary>Optional explicit formatting of a document or a complete selected fragment.</summary>
    public IEditorFormatter? Formatter { get; init; }
    /// <summary>Optional call information for the current argument.</summary>
    public ISignatureHelpProvider? Signatures { get; init; }
    /// <summary>Optional source navigation inside this revision or to another host document.</summary>
    public ISymbolNavigationProvider? Navigation { get; init; }
    /// <summary>Optional producer of proposed changes. Never applies edits or opens files.</summary>
    public IRenameProvider? Rename { get; init; }

    /// <summary>Keep token colors only, without contextual hover, diagnostics or editing services.
    /// Use for a comparison where live metadata does not describe either revision.</summary>
    public EditorLanguage HighlightOnly() => Analyzer == null ? new() : new(new Highlighting(Analyzer));

    private sealed class Highlighting(ILanguageAnalyzer source) : ILanguageAnalyzer
    {
        public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
        {
            var analysis = await source.AnalyzeAsync(snapshot, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new() { Tokens = [.. analysis.Tokens.Select(t => t with { Hover = null })] };
        }
    }
}

/// <summary>Propose local, explicit corrections. Never apply edits inside a provider.</summary>
public interface ICodeActionProvider
{
    /// <summary>Read one captured range on a worker and return snapshot-bound proposals.</summary>
    ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range, CancellationToken cancellationToken);
}

/// <summary>Display text and optional emphasis range within that text, not the document.</summary>
public sealed record SignatureHelp(string Label, TextSpan? ActiveParameter = null);

/// <summary>Resolve a call at a zero-based UTF-16 insertion point.</summary>
public interface ISignatureHelpProvider
{
    /// <summary>Return null if the call or its signature cannot be determined.</summary>
    ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken);
}

/// <summary>A location in a known document. The host checks the URI and revision again before selection.</summary>
public sealed record DocumentLocation(Uri Uri, TextSnapshot Snapshot, TextSpan Span);

/// <summary>Local declaration and ordered uses, with optional targets in other documents.</summary>
public sealed record SymbolTargets(TextSpan? Definition, ImmutableArray<TextSpan> References)
{
    /// <summary>A declaration outside the requested snapshot, never a request to read from disk.</summary>
    public DocumentLocation? ExternalDefinition { get; init; }
    /// <summary>References in other registered documents.</summary>
    public ImmutableArray<DocumentLocation> ExternalReferences { get; init; } = [];
}

/// <summary>Proposed text replacements in one document, relative to its original snapshot.</summary>
public sealed record RenameDocument(Uri Uri, TextSnapshot Snapshot, ImmutableArray<TextEdit> Edits);

/// <summary>Data only. Review all documents together; a stale member invalidates the whole preview.</summary>
public sealed record RenamePreview(ImmutableArray<RenameDocument> Documents);

/// <summary>Plan an explicit symbol rename, without executing commands or writing to any document.</summary>
public interface IRenameProvider
{
    /// <summary>Return null if there is no complete, representable proposal.</summary>
    ValueTask<RenamePreview?> PreviewRenameAsync(TextSnapshot snapshot, int offset, string newName,
        CancellationToken cancellationToken);
}

/// <summary>Resolve a symbol by identity rather than searching for equal words.</summary>
public interface ISymbolNavigationProvider
{
    /// <summary>Return null for ambiguous or unresolved symbols.</summary>
    ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken);

    /// <summary>Limit expensive lookups when the caller only needs one kind of target.</summary>
    ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, SymbolQuery query,
        CancellationToken cancellationToken) => GetTargetsAsync(snapshot, offset, cancellationToken);
}

/// <summary>Requested symbol information for an interactive command.</summary>
public enum SymbolQuery
{
    /// <summary>Find a declaration.</summary>
    Definition,
    /// <summary>Find usages.</summary>
    References,
    /// <summary>Resolve both declaration and usages.</summary>
    All
}

/// <summary>Produces revision-specific decorations and problems. Shared analyzers must support concurrent callers.</summary>
public interface ILanguageAnalyzer
{
    /// <summary>Read an immutable revision on a worker. Do not modify the document or access controls.</summary>
    ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>Optional analyzer capability for diagnostics that arrive after syntax analysis.
/// Notifications may originate on a worker thread. A default array means no current report.</summary>
public interface IVersionedDiagnostics
{
    /// <summary>Raised after a new report is available for this exact revision.</summary>
    event Action<TextSnapshot>? DiagnosticsChanged;
    /// <summary>Obtain the cached, bounded report without blocking or starting work.</summary>
    ImmutableArray<Diagnostic> GetDiagnostics(TextSnapshot snapshot);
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
    /// <summary>Other explicit alternatives for this diagnostic, applied one at a time.</summary>
    public ImmutableArray<QuickFix> Alternatives { get; init; } = [];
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
    /// <summary>Contextual notices for a problems list. These do not create inline markers.</summary>
    public ImmutableArray<Diagnostic> Notices { get; init; } = [];
    /// <summary>False when an empty list means diagnostics have not been supplied.</summary>
    public bool HasDiagnosticReport { get; init; } = true;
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
    string? Detail = null, string? Description = null, TextSpan? Placeholder = null)
{
    /// <summary>Editable stops after Placeholder, relative to InsertText and in increasing text order.</summary>
    public ImmutableArray<TextSpan> AdditionalStops { get; init; } = [];

    /// <summary>Optional disjoint changes to this same revision, for example an import.</summary>
    public ImmutableArray<TextEdit> AdditionalEdits { get; init; } = [];
}

/// <summary>The revision and absolute UTF-16 insertion position captured for one request.</summary>
public sealed record CompletionRequest(TextSnapshot Snapshot, int Offset)
{
    /// <summary>True for a completion command, false for typing or an unspecified caller.
    /// Providers can reserve expensive lookups for deliberate requests.</summary>
    public bool IsExplicit { get; init; }

    /// <summary>Commit a suggestion atomically. Reject stale, ambiguous or invalid edits and snippet stops.</summary>
    public bool TryApply(EditorSession view, CompletionItem item)
    {
        var doc = view.Document;
        var range = item.Replacement;
        if (doc.IsReadOnly || view.Selections.Length != 1 || view.HasSelection ||
            Snapshot != doc.Snapshot || Snapshot.GetOffset(view.Caret) != Offset ||
            !range.IsEditableIn(Snapshot) || Offset < range.Start || Offset > range.End ||
            item.InsertText is null || item.AdditionalStops.IsDefault || item.AdditionalEdits.IsDefault ||
            item.AdditionalStops.Length > 63 || item.AdditionalEdits.Length > 256 ||
            item.Placeholder is null && !item.AdditionalStops.IsEmpty) return false;

        var edits = new TextEdit[1 + item.AdditionalEdits.Length];
        edits[0] = new(Snapshot.GetPoint(range.Start), Snapshot.GetPoint(range.End), item.InsertText);
        long insertAt = range.Start;
        for (int i = 0; i < item.AdditionalEdits.Length; i++)
        {
            var edit = edits[i + 1] = item.AdditionalEdits[i];
            if (edit.Text is null || Snapshot.Clamp(edit.Start) != edit.Start || Snapshot.Clamp(edit.End) != edit.End ||
                edit.End.CompareTo(edit.Start) < 0) return false;
            if (edit.Start.CompareTo(edits[0].Start) < 0)
            {
                if (edit.End.CompareTo(edits[0].Start) > 0) return false;
                insertAt += edit.Text.Length - (Snapshot.GetOffset(edit.End) - Snapshot.GetOffset(edit.Start));
            }
        }
        if (insertAt < 0 || insertAt + item.InsertText.Length > int.MaxValue) return false;
        var stops = new TextSpan[1 + item.AdditionalStops.Length];
        for (int i = 0; i < stops.Length; i++)
        {
            var stop = i == 0 ? item.Placeholder ?? new TextSpan(item.InsertText.Length, 0) : item.AdditionalStops[i - 1];
            if (!stop.Fits(item.InsertText.Length)) return false;
            stops[i] = new((int)insertAt + stop.Start, stop.Length);
            if (i > 0 && (stops[i - 1].End > stops[i].Start || stops[i - 1].Start == stops[i].Start)) return false;
        }
        if (!doc.TryApplySuggestion(Snapshot, edits, stops)) return false;
        view.BeginSnippet(stops);
        return true;
    }
}
