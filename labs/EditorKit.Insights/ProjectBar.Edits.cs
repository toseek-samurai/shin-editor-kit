using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Workspace;

namespace EditorKit.Insights;

public sealed partial class ProjectBar
{
    private Dictionary<ProjectHit, QuickFix>? actions;
    private EditorLanguage? editLanguage;
    private string? suggestedName;

    private bool CanModify => editor is { IsReadOnly: false, IsComposing: false } && session?.CanEdit?.Invoke() == true;
    private bool CanRename => editor is { IsReadOnly: false, Language.Rename: { } provider } &&
        (session?.IsCurrent != null || provider is TypeScriptEdits && session?.CanEdit != null);

    private bool ValidRename()
    {
        if (session == null || proposal == null || origin == null || origin != editor?.Document?.Snapshot ||
            suggestedName != ui.Filter.Text || !ReferenceEquals(editor.Language, editLanguage)) return false;
        if (editLanguage?.Rename is TypeScriptEdits local)
            return proposal.Documents is [var change] && change.Uri == local.Identity && change.Snapshot == origin;
        return session.IsCurrent?.Invoke(proposal) == true;
    }

    public async Task ShowActionsAsync()
    {
        if (opening || !CanModify || session is not { } context ||
            editor?.Document?.Snapshot is not { } text || editor.Language is not { } language ||
            editor.Selections.Length != 1) return;
        Dismiss();
        var anchor = text.GetOffset(editor.Anchor);
        var caret = text.GetOffset(editor.Caret);
        var range = new TextSpan(Math.Min(anchor, caret), Math.Abs(anchor - caret));
        var report = editor.Analysis;
        origin = text;
        editLanguage = language;
        actions = [];
        ui.Heading.Text = "Code actions";
        ui.Heading.IsVisible = true;
        ui.Filter.IsVisible = ui.Go.IsVisible = false;
        ui.ApplyEdit.IsVisible = true;
        ui.ApplyEdit.IsEnabled = false;
        ui.Status.Text = "Reading...";
        ui.PanelBox.Height = 198;
        ui.PanelBox.IsVisible = true;
        ui.Close.Focus();
        using var owner = new CancellationTokenSource();
        request = owner;
        try
        {
            var fixes = await Task.Run(() => CodeActionSources.CollectAsync(language, report, text, range, owner.Token), owner.Token);
            if (request != owner || !ReferenceEquals(session, context) || !CanModify || editor.Document?.Snapshot != text ||
                !ReferenceEquals(editor.Language, language) || actions == null) return;
            foreach (var fix in fixes)
            {
                var first = fix.Edits[0];
                var offset = text.GetOffset(first.Start);
                actions.TryAdd(new(context.Key, fix.Title, fix.Edits.Length == 1 ? "1 edit" : $"{fix.Edits.Length} edits",
                    text, new(offset, text.GetOffset(first.End) - offset)), fix);
            }
            results = [.. actions.Keys];
            ApplyFilter();
            ui.Status.Text = results.Length == 0 ? "No actions available" : $"{results.Length} available";
            if (results.Length > 0) ui.Hits.Focus();
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception) { if (request == owner) ui.Status.Text = "Unavailable"; }
        finally { if (request == owner) request = null; }
    }

    // The diff being inspected is the only proposal that may be committed.
    // Never run a provider command, save, execute a query or silently recompute edits.
    public bool ApplyReviewed()
    {
        if (!IsOpen || !IsEffectivelyEnabled || !IsEffectivelyVisible || !CanModify ||
            origin == null || editor?.Document is not { } doc || doc.Snapshot != origin ||
            !ReferenceEquals(editLanguage, editor.Language) || Selected is not { } chosen) return false;
        bool success;
        if (renaming && ValidRename() && proposal is { } plan)
        {
            success = editLanguage?.Rename is TypeScriptEdits
                ? new QuickFix("Rename", origin, plan.Documents[0].Edits.AsSpan()).TryApply(doc)
                : session?.ApplyRename?.Invoke(plan) == true;
        }
        else if (actions?.TryGetValue(chosen, out var action) == true) success = action.TryApply(doc);
        else success = false;
        if (success) Dismiss(true);
        else
        {
            ui.Status.Text = "Review again";
            ui.ApplyEdit.IsEnabled = false;
        }
        return success;
    }

    private void PreviewEdit(TextSnapshot text, TextEdit edit)
    {
        bool single = edit.Start.Line == edit.End.Line && !edit.Text.Contains('\n') && !edit.Text.Contains('\r') &&
            text.GetLineLength(edit.Start.Line) <= 180;
        ui.Lines.Children.Add(new TextBlock
        {
            Text = $"{edit.Start.Line + 1}:{edit.Start.Column + 1}", Foreground = NormalText, FontSize = 11,
            Margin = new Thickness(0, 3, 0, 2)
        });
        if (single)
        {
            string line = text.GetLine(edit.Start.Line);
            Part("- ", line, ProblemRed);
            Part("+ ", line[..edit.Start.Column] + edit.Text + line[edit.End.Column..], ActiveText);
        }
        else
        {
            if (edit.Start != edit.End) Part("- ", text.GetText(edit.Start, edit.End), ProblemRed);
            if (edit.Text.Length > 0) Part("+ ", edit.Text, ActiveText);
        }

        void Part(string sign, string value, IBrush brush) => ui.Lines.Children.Add(new TextBlock
        {
            Text = sign + value, Foreground = brush, FontFamily = Mono, FontSize = 11.5, TextWrapping = TextWrapping.Wrap
        });
    }
}
