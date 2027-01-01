using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Workspace;

namespace EditorKit.Insights;

public sealed partial class ProjectBar
{
    private static readonly IBrush ProblemRed = Brush.Parse("#FFA89C");
    private static readonly IBrush ProblemAmber = Brush.Parse("#F4C582");
    private ProjectDiagnostics diagnostics = new();
    private Task<DocumentOutline?> structure = Task.FromResult<DocumentOutline?>(null);
    private CancellationTokenSource? outlining;
    private DocumentOutline? map;

    public string Breadcrumb { get; private set; } = "";
    private (int Width, int Scope)? trailState;
    public string DocumentationText => ui.Signature.Text + "\n" + ui.Description.Text;
    public int IssueCount { get; private set; }

    private void AnalyzeView()
    {
        outlining?.Cancel();
        outlining = null;
        structure = Task.FromResult<DocumentOutline?>(null);
        map = null;
        trailState = null;
        if (session != null && editor?.Document?.Snapshot is { } text &&
            editor.Analysis is { } report && editor.Language is { } language)
        {
            diagnostics.Remember(text, language, report);
            outlining = new();
            structure = OutlineAsync(text, language, report, session.LanguageId, outlining);
        }
        RefreshProblems();
    }

    private async Task<DocumentOutline?> OutlineAsync(TextSnapshot text, EditorLanguage language,
        LanguageAnalysis report, string languageId, CancellationTokenSource owner)
    {
        using var lifetime = owner;
        var token = owner.Token;
        try
        {
            // Let typing, completion and diagnostics run before optional navigation work.
            await Task.Delay(160, token);
            var result = await Task.Run(async () =>
            {
                var entries = new List<DocumentSymbol>();
                if (language.Analyzer is IDocumentSymbols syntax)
                    entries.AddRange(syntax.GetSymbols(text));
                else if (language.Analyzer is ITypeScriptHints service)
                {
                    var outline = await service.SymbolsAsync(text, token).ConfigureAwait(false);
                    if (outline.ValueKind == JsonValueKind.Array)
                        foreach (var r in outline.EnumerateArray())
                            entries.Add(new(r[1].GetString()!, r[2].GetString()!,
                                new(r[3].GetInt32(), r[4].GetInt32()), new(r[5].GetInt32(), r[6].GetInt32())));
                }
                return DocumentOutline.Create(text, report, languageId, entries, token);
            }, token);
            if (outlining != owner || editor?.Document?.Snapshot != text || !ReferenceEquals(editor.Language, language)) return null;
            map = result;
            UpdateTrail();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception) { return null; } // Optional language services may be unavailable.
        finally { if (outlining == owner) outlining = null; }
    }

    private void CaretChanged(object? sender, EventArgs args) => UpdateTrail();

    private void UpdateTrail()
    {
        if (session == null || editor?.Document?.Snapshot is not { } text)
        {
            trailState = null;
            Breadcrumb = "";
            ui.Crumbs.Children.Clear();
            ToolTip.SetTip(ui.Crumbs, null);
            return;
        }
        int available = (int)ui.Crumbs.Bounds.Width;
        int offset = map?.Snapshot == text ? text.GetOffset(editor.Caret) : 0;
        int scope = map?.Snapshot == text ? map.ScopeAt(offset) : -1;
        if (trailState == (available, scope)) return;
        trailState = (available, scope);
        var path = scope < 0 ? [] : map!.PathAt(offset);
        Breadcrumb = string.Join(" / ", path.Select(n => n.Name).Prepend(session.Name));
        ToolTip.SetTip(ui.Crumbs, Breadcrumb);
        ui.Crumbs.Children.Clear();
        if (available < 30) return;
        int count = Math.Clamp(available / 96, 1, Math.Min(6, path.Count + 1));
        for (int i = path.Count - count; i < path.Count; i++)
        {
            if (ui.Crumbs.Children.Count > 0)
                ui.Crumbs.Children.Add(new TextBlock
                {
                    Text = "/", FontSize = 11, Width = 9, Foreground = NormalText,
                    VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
                });
            var node = i < 0 ? null : path[i];
            string name = node?.Name ?? session.Name;
            var button = new Button
            {
                MaxWidth = (available - (count - 1) * 9) / count,
                Content = new TextBlock { Text = name, FontSize = 11, Foreground = ActiveText,
                    TextTrimming = TextTrimming.CharacterEllipsis }
            };
            button.Classes.Add("nav");
            button.Click += async (_, _) =>
            {
                if (session == null || editor?.Document?.Snapshot != text) return;
                if (node == null) await ShowAsync(ProjectAction.Structure);
                else await NavigateAsync(session.Key, text, node.Selection, null, null);
            };
            ui.Crumbs.Children.Add(button);
        }
    }

    private ProjectHit[] CollectProblems()
    {
        if (session == null || editor?.Document is not { } doc) return [];
        return diagnostics.Collect(session.Files?.Invoke() ?? [new(session.Key, session.Name, doc.Snapshot, editor.Language)]);
    }

    public void RefreshProblems()
    {
        var rows = CollectProblems();
        IssueCount = rows.Length;
        ui.ProblemCount.Text = rows.Length == 0 ? "" : rows.Length >= 100 ? "99+" : rows.Length.ToString();
        ui.ProblemCount.Foreground = ui.ProblemIcon.Stroke = rows.Length == 0 ? NormalText :
            rows[0].Severity == DiagnosticSeverity.Error ? ProblemRed : ProblemAmber;
        if (IsOpen && !renaming && actions == null && currentAction == ProjectAction.Problems)
        {
            results = rows;
            ApplyFilter();
        }
    }

    private async Task ExplainAsync(ProjectSession context, TextSnapshot text, EditorLanguage? language,
        TextPoint caret, CancellationTokenSource owner)
    {
        ui.Filter.IsVisible = ui.Go.IsVisible = ui.Results.IsVisible = false;
        ui.Heading.IsVisible = ui.Documentation.IsVisible = true;
        ui.Heading.Text = "Quick documentation";
        ui.Close.Focus();
        ui.Documentation.ScrollToHome();
        int offset = text.GetOffset(caret);
        var analysis = editor?.Analysis;
        string? signature = null;
        string? description = null;
        if (analysis != null)
        {
            int i = analysis.FirstTokenAt(offset);
            if (i < analysis.Tokens.Length && analysis.Tokens[i].Span.Contains(offset))
                signature = analysis.Tokens[i].Hover;
            else if (i > 0 && analysis.Tokens[i - 1].Span.End == offset)
                signature = analysis.Tokens[i - 1].Hover;
        }
        if (language?.Analyzer is ITypeScriptHints service)
        {
            var answer = await service.DocumentationAsync(text, offset, owner.Token);
            if (answer.ValueKind == JsonValueKind.Array)
            {
                signature = answer[2].GetString();
                description = answer[3].GetString();
            }
        }
        if (request != owner || session != context || editor?.Document?.Snapshot != text ||
            !ReferenceEquals(editor.Language, language)) return;
        if (analysis?.DiagnosticAt(offset) is { } issue)
            description = string.IsNullOrEmpty(description) ? issue.Message : description + "\n\n" + issue.Message;
        ui.Heading.Text = string.Join("  /  ", new[] { context.Name, analysis?.LanguageAt(offset) ?? context.LanguageId }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        ui.Status.Text = $"{caret.Line + 1}:{caret.Column + 1}";
        ui.Signature.Text = string.IsNullOrWhiteSpace(signature) ? "No documentation available" : signature;
        ui.Description.Text = description;
        ui.PanelBox.Height = string.IsNullOrEmpty(description) && ui.Signature.Text.Length < 72 ? 100 : 186;
    }
}
