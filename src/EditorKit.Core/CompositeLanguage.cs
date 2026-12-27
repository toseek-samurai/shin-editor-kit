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
    ICompletionProvider? OuterCompletion = null);

/// <summary>Combines a host parse with embedded providers without putting host syntax in the view.</summary>
public sealed class CompositeLanguage : ILanguageAnalyzer, ICompletionProvider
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
        return new(provider, provider);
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
                foreach (var d in result.Diagnostics)
                {
                    if (map.TryToHost(d.Span, out var span))
                        problems.Add(d with { Span = span, Fix = TranslateFix(region, d.Fix) });
                    else if (map.Fragments(d.Span).FirstOrDefault() is { Length: > 0 } fragment)
                        problems.Add(d with { Span = fragment, Fix = null });
                }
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
        LanguageRegion? chosen = null;
        int caret = 0;
        foreach (var candidate in layout.Regions)
        {
            var map = candidate.Projection;
            if (chosen is not null && chosen.Projection.Region.Length <= map.Region.Length) continue;
            if (!map.TryToContent(request.Offset, out int offset)) continue;
            chosen = candidate;
            caret = offset;
        }

        if (chosen is null)
        {
            if (layout.OuterCompletion is not { } outer) return [];
            var outside = await outer.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return outside;
        }
        if (chosen.Language.Completion is not { } provider) return [];
        var projection = chosen.Projection;
        var items = await provider.CompleteAsync(new(projection.Content, caret), cancellationToken).ConfigureAwait(false);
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
            if (stop is { } relative)
            {
                if (!relative.Fits(item.InsertText.Length)) continue;
                if (chosen.Encode is { } encode)
                    stop = new(encode(item.InsertText[..relative.Start]).Length,
                        encode(item.InsertText[relative.Start..relative.End]).Length);
            }
            if (chosen.Allows is not null && !chosen.Allows([ToEdit(request.Snapshot, range, insert)])) continue;
            results.Add(item with { Replacement = range, InsertText = insert, Placeholder = stop });
        }
        return results.ToImmutable();
    }

    private static QuickFix? TranslateFix(LanguageRegion region, QuickFix? fix)
    {
        var map = region.Projection;
        var content = map.Content;
        if (fix is null || fix.Snapshot != content || fix.Edits.IsEmpty) return null;
        var edits = ImmutableArray.CreateBuilder<TextEdit>(fix.Edits.Length);
        foreach (var edit in fix.Edits)
        {
            if (edit.Start != content.Clamp(edit.Start) || edit.End != content.Clamp(edit.End)) return null;
            int from = content.GetOffset(edit.Start);
            int length = content.GetOffset(edit.End) - from;
            if (!map.TryToHost(new(from, length), out var span) || !span.IsEditableIn(map.Host)) return null;
            edits.Add(ToEdit(map.Host, span, region.Encode?.Invoke(edit.Text) ?? edit.Text));
        }
        var batch = edits.MoveToImmutable();
        if (region.Allows is not null && !region.Allows(batch)) return null;
        return new(fix.Title, map.Host, batch.AsSpan());
    }

    private static TextEdit ToEdit(TextSnapshot snapshot, TextSpan span, string value) =>
        new(snapshot.GetPoint(span.Start), snapshot.GetPoint(span.End), value);
}
