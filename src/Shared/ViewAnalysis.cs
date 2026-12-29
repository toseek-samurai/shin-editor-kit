using EditorKit.Core;

namespace EditorKit.Views;

// Toolkit-independent lifetime of a single view's analysis. Only late diagnostic
// notifications can originate outside the UI thread.
internal sealed class ViewAnalysis(Action<Action> dispatch)
{
    private readonly LanguageWorker<(LanguageAnalysis Result, DiagnosticIndex? Issues)> worker = new();
    private IVersionedDiagnostics? reports;
    private EditorLanguage? language;
    private EditorDocument? document;

    public LanguageAnalysis? Current { get; private set; }
    public DiagnosticIndex? Issues { get; private set; }
    public event Action<bool>? Changed;
    public event Action<Exception>? Failed;

    public void Request(EditorDocument? source, EditorLanguage? services, bool editing)
    {
        worker.Cancel();
        document = source;
        language = services;
        var analyzer = services?.Analyzer;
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
        if (source is not null && services != null && (analyzer != null || services.AdditionalDiagnostics != null))
        {
            var basis = source.Snapshot;
            worker.Submit(async token =>
            {
                var result = analyzer == null ? new LanguageAnalysis() :
                    await analyzer.AnalyzeAsync(basis, token).ConfigureAwait(false);
                return (result, services.IndexDiagnostics(basis, result.Diagnostics, token));
            }, pair => Publish(pair.Result, pair.Issues), error =>
            {
                var failure = new LanguageAnalysis { Diagnostics = [new(default, "Language analysis failed.")] };
                Publish(failure, services.IndexDiagnostics(basis, failure.Diagnostics));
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

    private void ReportChanged(TextSnapshot snapshot) => dispatch(() =>
    {
        if (RefreshReport(snapshot)) Changed?.Invoke(false);
    });

    private bool RefreshReport(TextSnapshot snapshot)
    {
        if (document?.Snapshot != snapshot || reports is null || Current is not { } previous) return false;
        var items = reports.GetDiagnostics(snapshot);
        if (items.IsDefault || previous.HasDiagnosticReport && previous.Diagnostics == items) return false;
        Issues = language!.IndexDiagnostics(snapshot, items);
        Current = previous with { Diagnostics = Issues?.Items ?? [], HasDiagnosticReport = true };
        return true;
    }
}
