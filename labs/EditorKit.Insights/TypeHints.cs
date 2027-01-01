using System.Text.Json;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Insights;

/// <summary>Opt-in compiler hints scoped to one attached editor. Disposing removes the projection.</summary>
public sealed class TypeHints : IDisposable
{
    private readonly CodeEditor editor;
    private CancellationTokenSource? pending;
    private (TextSnapshot?, EditorLanguage?) stamp;
    private bool enabled = true;
    private bool disposed;

    public TypeHints(CodeEditor editor)
    {
        this.editor = editor;
        editor.AnalysisChanged += Changed;
        Refresh();
    }

    public bool Supported => editor.Language?.Analyzer is ITypeScriptHints;
    public int Count { get; private set; }
    public bool Enabled
    {
        get => enabled;
        set { if (enabled != value) { enabled = value; Refresh(); } }
    }

    private void Changed(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var text = enabled && Supported && editor.Analysis is { HasDiagnosticReport: true } ? editor.Document?.Snapshot : null;
        if (text == null || text.Length is 0 or > 64000)
        {
            Reset();
            return;
        }
        if (stamp == (text, editor.Language)) return;
        Reset();
        stamp = (text, editor.Language);
        pending = new();
        _ = RequestAsync(text, editor.Language!, pending);
    }

    private async Task RequestAsync(TextSnapshot text, EditorLanguage language, CancellationTokenSource owner)
    {
        using var lifetime = owner;
        try
        {
            var token = owner.Token;
            await Task.Delay(120, token);
            if (language.Analyzer is not ITypeScriptHints provider) return;
            var result = await provider.HintsAsync(text, token);
            if (pending != owner || token.IsCancellationRequested || editor.Language != language ||
                editor.Document?.Snapshot != text || result.ValueKind != JsonValueKind.Array) return;
            var rows = result.EnumerateArray().Select(row => (row[0].GetInt32(), row[1].GetString()!)).ToArray();
            editor.SetHints(rows);
            Count = rows.Length;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception) { /* A missing optional compiler must not replace the editor's diagnostic report. */ }
        finally { if (pending == owner) pending = null; }
    }

    private void Reset()
    {
        pending?.Cancel();
        pending = null;
        stamp = default;
        if (Count > 0) editor.SetHints(null);
        Count = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        editor.AnalysisChanged -= Changed;
        Reset();
    }
}
