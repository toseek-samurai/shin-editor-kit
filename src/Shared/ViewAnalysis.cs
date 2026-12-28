using EditorKit.Core;

namespace EditorKit.Views;

// Toolkit-independent lifetime of a single view's analysis. Only late diagnostic
// notifications can originate outside the UI thread.
internal sealed class ViewAnalysis(Action<Action> dispatch)
{
    private readonly LanguageWorker<(LanguageAnalysis Result, DiagnosticIndex? Issues)> worker = new();
    private IVersionedDiagnostics? reports;
    private EditorDocument? document;

    public LanguageAnalysis? Current { get; private set; }
    public DiagnosticIndex? Issues { get; private set; }
    public event Action<bool>? Changed;
    public event Action<Exception>? Failed;

    public void Request(EditorDocument? source, ILanguageAnalyzer? analyzer, bool editing)
    {
        worker.Cancel();
        document = source;
        var next = source is null ? null : analyzer as IVersionedDiagnostics;
        if (reports != next)
        {
            if (reports is not null) reports.DiagnosticsChanged -= ReportChanged;
            reports = next;
            if (reports is not null) reports.DiagnosticsChanged += ReportChanged;
        }

        bool cleared = Current is not null;
        Current = null;
        Issues = null;
        if (source is not null && analyzer is not null)
        {
            var basis = source.Snapshot;
            worker.Submit(async token =>
            {
                var result = await analyzer.AnalyzeAsync(basis, token).ConfigureAwait(false);
                return (result, Index(basis, result, token));
            }, pair => Publish(pair.Result, pair.Issues), error =>
            {
                var failure = new LanguageAnalysis { Diagnostics = [new(default, "Language analysis failed.")] };
                Publish(failure, Index(basis, failure, default));
                Failed?.Invoke(error);
            }, editing ? 30 : 0);

            void Publish(LanguageAnalysis result, DiagnosticIndex? index)
            {
                if (source != document || source.Snapshot != basis) return;
                Issues = index;
                var items = index?.Items ?? [];
                Current = result.Diagnostics == items ? result : result with { Diagnostics = items };
                RefreshReport(basis);
                Changed?.Invoke(true);
            }
        }
        if (cleared) Changed?.Invoke(false);
    }

    private static DiagnosticIndex? Index(TextSnapshot basis, LanguageAnalysis result, CancellationToken token) =>
        result.Diagnostics.IsDefaultOrEmpty ? null : new(basis, result.Diagnostics, token);

    private void ReportChanged(TextSnapshot snapshot) => dispatch(() =>
    {
        if (RefreshReport(snapshot)) Changed?.Invoke(false);
    });

    private bool RefreshReport(TextSnapshot snapshot)
    {
        if (document?.Snapshot != snapshot || reports is null || Current is not { } previous) return false;
        var items = reports.GetDiagnostics(snapshot);
        if (items.IsDefault || previous.HasDiagnosticReport && previous.Diagnostics == items) return false;
        Issues = items.IsEmpty ? null : new DiagnosticIndex(snapshot, items);
        Current = previous with { Diagnostics = Issues?.Items ?? [], HasDiagnosticReport = true };
        return true;
    }
}
