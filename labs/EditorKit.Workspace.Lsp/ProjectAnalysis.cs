using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Workspace.Lsp;

// Prefer local syntax for colors and folds. A pushed report augments that
// revision's parser findings instead of replacing them (including quick fixes).
internal sealed class ProjectAnalysis(ILanguageAnalyzer remote, ILanguageAnalyzer? local)
    : ILanguageAnalyzer, IVersionedDiagnostics, IDocumentSymbols
{
    private sealed record Report(TextSnapshot Text, ImmutableArray<Diagnostic> Local,
        ImmutableArray<Diagnostic> Server, ImmutableArray<Diagnostic> Combined);
    private volatile Report? last;
    private readonly IVersionedDiagnostics reports = (IVersionedDiagnostics)remote;

    public event Action<TextSnapshot>? DiagnosticsChanged
    {
        add => reports.DiagnosticsChanged += value;
        remove => reports.DiagnosticsChanged -= value;
    }

    public ImmutableArray<DocumentSymbol> GetSymbols(TextSnapshot snapshot) =>
        local is IDocumentSymbols syntax ? syntax.GetSymbols(snapshot) : [];

    public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (local == null) return await remote.AnalyzeAsync(snapshot, cancellationToken).ConfigureAwait(false);
        var syntax = await local.AnalyzeAsync(snapshot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        last = new(snapshot, syntax.Diagnostics, default, syntax.Diagnostics);
        var items = GetDiagnostics(snapshot);
        return items.IsDefault ? syntax : syntax with { Diagnostics = items, HasDiagnosticReport = true };
    }

    public ImmutableArray<Diagnostic> GetDiagnostics(TextSnapshot snapshot)
    {
        var pushed = reports.GetDiagnostics(snapshot);
        if (local == null || pushed.IsDefault) return pushed;
        if (last is not { } cache || cache.Text != snapshot) return default;
        if (pushed == cache.Server) return cache.Combined;
        var merged = cache.Local.IsEmpty ? pushed : pushed.IsEmpty ? cache.Local :
            cache.Local.Concat(pushed).DistinctBy(d => (d.Span, d.Code, d.Message)).OrderBy(d => d.Span.Start).ToImmutableArray();
        last = cache with { Server = pushed, Combined = merged };
        return merged;
    }
}
