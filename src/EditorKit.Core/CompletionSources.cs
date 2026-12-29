using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>Combines ordered providers. Put the cheapest source first. Candidates keep provider rank,
/// then source order. Only equal proposals are collapsed, never just matching labels.</summary>
public sealed class CompletionSources : ICompletionProvider
{
    private readonly ImmutableArray<ICompletionProvider> providers;

    /// <summary>Use up to eight independent sources for the same document and permission context.</summary>
    public CompletionSources(params ReadOnlySpan<ICompletionProvider> sources)
    {
        if (sources.Length is 0 or > 8) throw new ArgumentOutOfRangeException(nameof(sources));
        foreach (var source in sources) ArgumentNullException.ThrowIfNull(source);
        providers = [.. sources];
    }

    /// <inheritdoc/>
    public bool IsTrigger(char typed)
    {
        foreach (var provider in providers)
            if (provider.IsTrigger(typed)) return true;
        return false;
    }

    /// <inheritdoc/>
    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        => CompleteAsync(request, null, token);

    /// <summary>Report partial lists in order before requesting slower sources. The caller owns dispatch
    /// and stale-result checks. At most 256 distinct suggestions are returned.</summary>
    public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request,
        IProgress<ImmutableArray<CompletionItem>>? progress, CancellationToken token)
    {
        var result = ImmutableArray.CreateBuilder<CompletionItem>();
        var seen = new HashSet<CompletionItem>();
        for (int i = 0; i < providers.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var items = await providers[i].CompleteAsync(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (items.IsDefaultOrEmpty) continue;
            int previous = result.Count;
            foreach (var item in items)
            {
                if (seen.Add(item)) result.Add(item);
                if (result.Count == 256) return result.ToImmutable();
            }
            if (i + 1 < providers.Length && result.Count > previous) progress?.Report(result.ToImmutable());
        }
        return result.ToImmutable();
    }
}
