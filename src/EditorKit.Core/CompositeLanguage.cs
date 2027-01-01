using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>A host-selected child provider and its mapping for one revision.</summary>
public sealed record LanguageRegion(string Name, TextProjection Projection, EditorLanguage Language)
{
    /// <summary>Optional concatenation-preserving host encoder. Used for both inserts and snippet stops.</summary>
    public Func<string, string>? Encode { get; init; }
    /// <summary>Reject a complete batch of translated host edits that would change delimiters.</summary>
    public Func<ImmutableArray<TextEdit>, bool>? Allows { get; init; }
}

/// <summary>Structural host parse. Outer decorations must leave the embedded literal ranges free.</summary>
public sealed record LanguageLayout(LanguageAnalysis Outer, ImmutableArray<LanguageRegion> Regions,
    ICompletionProvider? OuterCompletion = null)
{
    /// <summary>Signature provider for text outside the child regions.</summary>
    public ISignatureHelpProvider? OuterSignatures { get; init; }
    /// <summary>Navigation for text outside the child regions.</summary>
    public ISymbolNavigationProvider? OuterNavigation { get; init; }
}

/// <summary>Combines a host parse with embedded providers without putting host syntax in the view.</summary>
public sealed class CompositeLanguage : ILanguageAnalyzer, ICompletionProvider, ISignatureHelpProvider, ISymbolNavigationProvider
{
    private readonly Func<char, bool> trigger;
    private readonly LanguageRevisionCache<Revision> cache;

    private sealed class Revision(LanguageLayout layout)
    {
        public LanguageLayout Layout { get; } = layout;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public LanguageAnalysis? Analysis { get; set; }
    }

    private const int MaxDepth = 4;

    private CompositeLanguage(Func<TextSnapshot, CancellationToken, LanguageLayout> parse, Func<char, bool> trigger)
    {
        cache = new((host, token) =>
        {
            var layout = parse(host, token);
            foreach (var region in layout.Regions)
                if (region.Projection.Host != host) throw new InvalidOperationException("Projection from another revision.");
            return new(layout);
        });
        this.trigger = trigger;
    }

    /// <summary>Parse on workers. The trigger runs on the input thread and must not parse the document.</summary>
    public static EditorLanguage Create(Func<TextSnapshot, CancellationToken, LanguageLayout> parse, Func<char, bool> trigger)
    {
        var provider = new CompositeLanguage(parse, trigger);
        return new(provider, provider) { Navigation = provider, Signatures = provider, CodeActions = new ChildActions(provider) };
    }

    /// <inheritdoc/>
    public bool IsTrigger(char typed) => trigger(typed);

    /// <inheritdoc/>
    public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.ProjectionDepth >= MaxDepth)
            return new() { Diagnostics = [new(default, "Embedded language depth limit.", DiagnosticSeverity.Information)] };
        var revision = cache.Get(snapshot, cancellationToken);
        var layout = revision.Layout;
        if (layout.Regions.IsEmpty) return layout.Outer;

        // A cancelled first analysis releases its slot without publishing.
        // A second pane can retry. Completion only needs the structural layout.
        await revision.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (revision.Analysis is { } cached) return cached;
            var outer = layout.Outer.Tokens;
            int next = 0;
            bool interleaved = false;
            var colors = ImmutableArray.CreateBuilder<SyntaxToken>();
            var problems = layout.Outer.Diagnostics.ToBuilder();
            var notices = layout.Outer.Notices.ToBuilder();
            var folds = layout.Outer.Folds.ToBuilder();
            var scopes = ImmutableArray.CreateBuilder<LanguageSpan>();
            foreach (var region in layout.Regions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var map = region.Projection;
                var inner = map.Content;
                if (inner.Length == 0 && map.Region.Length == 0) scopes.Add(new(map.Region, region.Name));
                else
                    foreach (var literal in map.Fragments(new(0, inner.Length))) scopes.Add(new(literal, region.Name));
                if (region.Language.Analyzer is not { } analyzer) continue;
                var result = await analyzer.AnalyzeAsync(inner, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (colors.Count == 0) colors.Capacity = outer.Length + result.Tokens.Length;
                foreach (var token in result.Tokens)
                {
                    if ((colors.Count & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (map.TryToHost(token.Span, out var span)) AddToken(token with { Span = span });
                    else
                        foreach (var part in map.Fragments(token.Span)) AddToken(token with { Span = part });
                }
                foreach (var scope in result.Languages)
                {
                    if (map.TryToHost(scope.Span, out var span)) scopes.Add(scope with { Span = span });
                    else
                        foreach (var part in map.Fragments(scope.Span)) scopes.Add(scope with { Span = part });
                }
                TranslateDiagnostics(region, result.Diagnostics, problems);
                TranslateDiagnostics(region, result.Notices, notices);
                foreach (var fold in result.Folds)
                {
                    if (fold.FirstLine < 0 || fold.LastLine <= fold.FirstLine || fold.LastLine >= inner.LineCount) continue;
                    int from = inner.GetOffset(new(fold.FirstLine, 0));
                    int to = inner.GetOffset(new(fold.LastLine, inner.GetLineLength(fold.LastLine)));
                    if (!map.TryToHost(new(from, to - from), out var span)) continue;
                    int first = snapshot.GetPoint(span.Start).Line;
                    int last = snapshot.GetPoint(span.End).Line;
                    if (last > first + 1) folds.Add(new(first, last));
                }
            }

            while (next < outer.Length) colors.Add(outer[next++]);
            if (interleaved) colors.Sort(static (a, b) => a.Span.Start.CompareTo(b.Span.Start));
            cancellationToken.ThrowIfCancellationRequested();
            return revision.Analysis = new()
            {
                Tokens = colors.DrainToImmutable(),
                Diagnostics = [.. problems.OrderBy(d => d.Span.Start)],
                Notices = [.. notices.OrderBy(d => d.Span.Start)],
                Folds = [.. folds.OrderBy(f => f.FirstLine)],
                Languages = scopes.ToImmutable()
            };

            // Ordered blocks are already sorted streams. Only a child nested
            // inside another child's hole may arrive out of source order.
            void AddToken(SyntaxToken token)
            {
                while (next < outer.Length && outer[next].Span.Start < token.Span.Start)
                    colors.Add(outer[next++]);
                if (colors.Count > 0 && colors[^1].Span.Start > token.Span.Start) interleaved = true;
                colors.Add(token);
            }
        }
        finally { revision.Gate.Release(); }
    }

    /// <inheritdoc/>
    public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Snapshot.ProjectionDepth >= MaxDepth || (uint)request.Offset > request.Snapshot.Length) return [];
        var layout = cache.Get(request.Snapshot, cancellationToken).Layout;
        var chosen = Resolve(layout, request.Offset, out int caret);
        if (chosen is null)
        {
            if (layout.OuterCompletion is not { } outer) return [];
            var outside = await outer.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return outside;
        }
        if (chosen.Language.Completion is not { } provider) return [];
        var projection = chosen.Projection;
        var items = await provider.CompleteAsync(request with { Snapshot = projection.Content, Offset = caret },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var results = ImmutableArray.CreateBuilder<CompletionItem>();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Replacement.Start > caret || item.Replacement.End < caret ||
                !item.Replacement.IsEditableIn(projection.Content) ||
                !projection.TryToHost(item.Replacement, out var range) || !range.IsEditableIn(request.Snapshot)) continue;
            string insert = chosen.Encode?.Invoke(item.InsertText) ?? item.InsertText;
            TextSpan? stop = item.Placeholder;
            if (item.AdditionalStops.IsDefault || item.AdditionalStops.Length > 63 ||
                item.AdditionalEdits.IsDefault || item.AdditionalEdits.Length > 256 ||
                stop is { } first && !first.Fits(item.InsertText.Length) ||
                item.AdditionalStops.Any(s => !s.Fits(item.InsertText.Length))) continue;
            TextSpan EncodeStop(TextSpan s) => chosen.Encode is not { } encode ? s :
                new(encode(item.InsertText[..s.Start]).Length, encode(item.InsertText[s.Start..s.End]).Length);
            var primary = ToEdit(request.Snapshot, range, insert);
            var extra = TranslateEdits(chosen, item.AdditionalEdits);
            if (extra.IsDefault || chosen.Allows is not null && !chosen.Allows([primary, .. extra])) continue;
            results.Add(item with
            {
                Replacement = range, InsertText = insert, Placeholder = stop is { } p ? EncodeStop(p) : null,
                AdditionalStops = item.AdditionalStops.IsEmpty ? [] : [.. item.AdditionalStops.Select(EncodeStop)],
                AdditionalEdits = extra
            });
        }
        return results.ToImmutable();
    }

    private static LanguageRegion? Resolve(LanguageLayout layout, int offset, out int caret)
    {
        LanguageRegion? chosen = null;
        caret = offset;
        foreach (var candidate in layout.Regions)
        {
            var map = candidate.Projection;
            if (chosen is not null && chosen.Projection.Region.Length <= map.Region.Length) continue;
            if (!map.TryToContent(offset, out int at)) continue;
            chosen = candidate;
            caret = at;
        }
        return chosen;
    }

    /// <inheritdoc/>
    public ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.ProjectionDepth >= MaxDepth || (uint)offset > snapshot.Length) return default;
        var layout = cache.Get(snapshot, token).Layout;
        var child = Resolve(layout, offset, out int position);
        var signatures = child is null ? layout.OuterSignatures : child.Language.Signatures;
        return signatures?.GetSignatureAsync(child?.Projection.Content ?? snapshot, position, token) ?? default;
    }

    /// <inheritdoc/>
    public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken token) =>
        GetTargetsAsync(snapshot, offset, SymbolQuery.All, token);

    /// <inheritdoc/>
    public async ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, SymbolQuery query,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.ProjectionDepth >= MaxDepth || (uint)offset > snapshot.Length) return null;
        var layout = cache.Get(snapshot, token).Layout;
        var child = Resolve(layout, offset, out int position);
        if (child is null)
            return layout.OuterNavigation is { } outer ? await outer.GetTargetsAsync(snapshot, offset, query, token).ConfigureAwait(false) : null;
        if (child.Language.Navigation is not { } navigation) return null;
        var map = child.Projection;
        var result = await navigation.GetTargetsAsync(map.Content, position, query, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result is null) return null;

        TextSpan? Map(TextSpan span) => span.IsEditableIn(map.Content) && map.TryToHost(span, out var target) &&
            target.IsEditableIn(snapshot) ? target : null;
        var references = ImmutableArray.CreateBuilder<TextSpan>();
        foreach (var reference in result.References)
        {
            token.ThrowIfCancellationRequested();
            if (Map(reference) is { } host) references.Add(host);
        }
        return result with
        {
            Definition = result.Definition is { } definition ? Map(definition) : null,
            References = references.ToImmutable()
        };
    }

    private sealed class ChildActions(CompositeLanguage owner) : ICodeActionProvider
    {
        public async ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.ProjectionDepth >= MaxDepth || !range.IsEditableIn(snapshot)) return [];
            var layout = owner.cache.Get(snapshot, cancellationToken).Layout;
            var child = Resolve(layout, range.Start, out int from);
            if (child?.Language.CodeActions is not { } provider ||
                !ReferenceEquals(Resolve(layout, range.End, out int to), child)) return [];
            var map = child.Projection;
            var local = new TextSpan(from, to - from);
            if (!local.IsEditableIn(map.Content) || !map.TryToHost(local, out var original) || original != range) return [];
            var actions = await provider.GetActionsAsync(map.Content, local, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (actions.IsDefaultOrEmpty) return [];
            return [.. actions.Take(16).Select(fix => TranslateFix(child, fix)).OfType<QuickFix>()];
        }
    }

    private static void TranslateDiagnostics(LanguageRegion region, ImmutableArray<Diagnostic> source,
        ImmutableArray<Diagnostic>.Builder target)
    {
        var map = region.Projection;
        foreach (var d in source)
        {
            if (map.TryToHost(d.Span, out var span))
                target.Add(d with
                {
                    Span = span, Fix = TranslateFix(region, d.Fix),
                    Alternatives = d.Alternatives.IsDefaultOrEmpty ? [] :
                        [.. d.Alternatives.Select(f => TranslateFix(region, f)).OfType<QuickFix>()]
                });
            else if (map.Fragments(d.Span).FirstOrDefault() is { Length: > 0 } fragment)
                target.Add(d with { Span = fragment, Fix = null, Alternatives = [] });
        }
    }

    private static QuickFix? TranslateFix(LanguageRegion region, QuickFix? fix)
    {
        if (fix is null || fix.Snapshot != region.Projection.Content || fix.Edits.IsDefaultOrEmpty) return null;
        var batch = TranslateEdits(region, fix.Edits);
        if (batch.IsDefault || region.Allows is not null && !region.Allows(batch)) return null;
        return new(fix.Title, region.Projection.Host, batch.AsSpan());
    }

    private static ImmutableArray<TextEdit> TranslateEdits(LanguageRegion region, ImmutableArray<TextEdit> source)
    {
        if (source.IsEmpty) return [];
        var map = region.Projection;
        var content = map.Content;
        var edits = ImmutableArray.CreateBuilder<TextEdit>(source.Length);
        foreach (var edit in source)
        {
            if (edit.Text is null || edit.Start != content.Clamp(edit.Start) || edit.End != content.Clamp(edit.End)) return default;
            int from = content.GetOffset(edit.Start);
            int length = content.GetOffset(edit.End) - from;
            if (!map.TryToHost(new(from, length), out var span) || !span.IsEditableIn(map.Host)) return default;
            edits.Add(ToEdit(map.Host, span, region.Encode?.Invoke(edit.Text) ?? edit.Text));
        }
        return edits.MoveToImmutable();
    }

    private static TextEdit ToEdit(TextSnapshot snapshot, TextSpan span, string value) =>
        new(snapshot.GetPoint(span.Start), snapshot.GetPoint(span.End), value);
}
