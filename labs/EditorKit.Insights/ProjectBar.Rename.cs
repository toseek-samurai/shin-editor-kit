using EditorKit.JavaScript;
using EditorKit.Workspace;

namespace EditorKit.Insights;

public sealed partial class ProjectBar
{
    public void StartRename()
    {
        if (!CanRename || editor?.Language?.Rename == null || editor.Document == null ||
            editor.IsComposing || editor.Selections.Length != 1) return;
        Dismiss();
        editLanguage = editor.Language;
        origin = editor.Document.Snapshot;
        renamePoint = editor.Anchor.CompareTo(editor.Caret) < 0 ? editor.Anchor : editor.Caret;
        renaming = true;
        ui.Filter.IsVisible = true;
        ui.Heading.IsVisible = false;
        ui.Filter.PlaceholderText = "New name";
        ui.PanelBox.Height = 198;
        ui.Go.IsEnabled = false;
        ui.ApplyEdit.IsVisible = CanModify && (session?.ApplyRename != null || editLanguage.Rename is TypeScriptEdits);
        ui.Status.Text = ui.ApplyEdit.IsVisible ? "Rename" : "Preview only";
        ui.PanelBox.IsVisible = true;
        ui.Filter.Focus();
    }

    private async Task UpdateRenameAsync()
    {
        request?.Cancel();
        request = null;
        proposal = null;
        suggestedName = null;
        ui.Hits.ItemsSource = null;
        results = [];
        ui.Go.IsEnabled = false;
        ui.ApplyEdit.IsEnabled = false;
        ui.Status.Text = ui.ApplyEdit.IsVisible ? "Rename" : "Preview only";
        if (session == null || editor?.Language?.Rename is not { } provider ||
            origin is not { } source || string.IsNullOrWhiteSpace(ui.Filter.Text)) return;
        string name = ui.Filter.Text;
        using var lifetime = new CancellationTokenSource();
        request = lifetime;
        try
        {
            await Task.Delay(180, lifetime.Token);
            var plan = await provider.PreviewRenameAsync(source, source.GetOffset(renamePoint), name, lifetime.Token);
            if (request != lifetime || origin != source || editor?.Language?.Rename != provider || ui.Filter.Text != name) return;
            proposal = plan;
            suggestedName = name;
            if (plan == null || !ValidRename()) { ui.Status.Text = "No preview"; return; }
            var hits = new List<ProjectHit>();
            foreach (var document in plan.Documents)
            {
                var text = document.Snapshot;
                foreach (var edit in document.Edits)
                {
                    int start = text.GetOffset(edit.Start);
                    hits.Add(new(provider is TypeScriptEdits ? session.Key : document.Uri.AbsoluteUri,
                        provider is TypeScriptEdits ? session.Name : document.Uri.Segments[^1],
                        $"{text.GetText(edit.Start, edit.End)} -> {edit.Text}", text, new(start, text.GetOffset(edit.End) - start)));
                }
            }
            results = [.. hits];
            ApplyFilter();
            int files = plan.Documents.Length;
            ui.Status.Text = $"{files} file{(files == 1 ? "" : "s")}  /  {hits.Count} edit{(hits.Count == 1 ? "" : "s")}";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception) { if (request == lifetime) ui.Status.Text = "Unavailable"; }
        finally { if (request == lifetime) request = null; }
    }
}
