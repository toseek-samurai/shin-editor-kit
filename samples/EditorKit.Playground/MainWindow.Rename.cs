using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using EditorKit.Core;
using EditorKit.Lsp;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private readonly Dictionary<Uri, Sample> serverFiles = [];
    private CancellationTokenSource? rename;
    private int renameOffset;

    internal static LspWorkspace ServerWorkspace(bool typescript)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Assets", typescript ? "TypeScript" : "Cpp");
        LspDocument Read(string file) => new(file, typescript ? "typescript" : "cpp", new(File.ReadAllText(Path.Combine(root, file))));
        return new(root, typescript ? [Read("pricing.ts"), Read("checkout.ts")] : [Read("pricing.hpp"), Read("order.cpp")]);
    }

    internal void AttachServer(LspWorkspace workspace, LspSession server)
    {
        foreach (var file in workspace.Documents)
        {
            var original = file.Document.Snapshot;
            var sample = new Sample(file.RelativePath, file.LanguageId == "typescript" ? "TypeScript / tsserver" : "C++ / clangd", "\uE462", "Mint", 0, original.GetText,
                server.GetLanguage(file.Document), source: file.Document);
            serverFiles.Add(new Uri(Path.Combine(workspace.RootDirectory, file.RelativePath)), sample);
            AddSample(sample);
        }
    }

    private void NavigateToSample(DocumentLocation target)
    {
        if (!serverFiles.TryGetValue(target.Uri, out var sample) || sample.Document.Snapshot != target.Snapshot) return;
        ActivateSample(sample);
        active.Select(target.Snapshot.GetPoint(target.Span.Start), target.Snapshot.GetPoint(target.Span.End));
        files[sample].BringIntoView();
    }

    private void ConfigureRename()
    {
        RenameButton.Click += (_, _) => OpenRename();
        RenameText.TextChanged += (_, _) => ResetPreview();
        PreviewButton.Click += async (_, _) => await PreviewAsync();
        Closed += (_, _) => DismissInspection();
        AddHandler(KeyDownEvent, (sender, args) =>
        {
            if (args.KeyModifiers != KeyModifiers.None) return;
            if (args.Key == Key.F2 && active.IsFocused && RenameButton.IsVisible && RenameButton.IsEnabled)
            {
                args.Handled = true;
                OpenRename();
            }
            else if (args.Key == Key.Escape && Inspection.IsVisible && !FindBar.IsVisible)
            {
                args.Handled = true;
                DismissInspection();
                active.Focus();
            }
            else if (args.Key == Key.Enter && RenameText.IsFocused)
            {
                args.Handled = true;
                _ = PreviewAsync();
            }
        }, RoutingStrategies.Tunnel);
    }

    private void OpenRename()
    {
        DismissInspection();
        if (active.IsReadOnly || active.Selections.Length != 1 || active.Language?.Rename is null) return;
        var first = active.Anchor.CompareTo(active.Caret) < 0 ? active.Anchor : active.Caret;
        renameOffset = current.Document.Snapshot.GetOffset(first);
        OpenInspection("Rename preview", $"{current.Name}  /  Line {first.Line + 1}");
        foreach (var sample in serverFiles.Values)
            if (sample != current) sample.Document.Changed += InvalidateInspection;
        RenameBar.IsVisible = true;
        RenameText.Text = "";
        ResetPreview();
        RenameText.Focus();
    }

    private void CancelRename()
    {
        if (!RenameBar.IsVisible) return;
        foreach (var sample in serverFiles.Values)
            if (sample != current) sample.Document.Changed -= InvalidateInspection;
        ResetPreview();
        RenameBar.IsVisible = false;
    }

    private void ResetPreview()
    {
        if (!RenameBar.IsVisible) return;
        rename?.Cancel();
        rename = null;
        InspectionRows.Children.Clear();
        RenameStatus.Text = "";
        PreviewButton.IsEnabled = !string.IsNullOrWhiteSpace(RenameText.Text);
    }

    private async Task PreviewAsync()
    {
        if (!RenameBar.IsVisible || current.Services?.Rename is not { } provider ||
            string.IsNullOrWhiteSpace(RenameText.Text)) return;
        ResetPreview();
        using var request = new CancellationTokenSource();
        rename = request;
        PreviewButton.IsEnabled = false;
        RenameStatus.Text = "Checking...";
        try
        {
            var result = await provider.PreviewRenameAsync(current.Document.Snapshot, renameOffset,
                RenameText.Text, request.Token);
            if (request != rename) return;
            if (result is null || result.Documents.Any(d =>
                !serverFiles.TryGetValue(d.Uri, out var target) || target.Document.Snapshot != d.Snapshot))
            {
                RenameStatus.Text = "No complete preview available";
                return;
            }
            int count = result.Documents.Sum(d => d.Edits.Length);
            var units = result.Documents.Length == 1 ? "1 document" : $"{result.Documents.Length} documents";
            RenameStatus.Text = $"{count} {(count == 1 ? "change" : "changes")} in {units}";
            foreach (var document in result.Documents)
                foreach (var edit in document.Edits)
                {
                    if (InspectionRows.Children.Count >= 100)
                    {
                        RenameStatus.Text = $"Showing 100 of {count} changes";
                        return;
                    }
                    var before = document.Snapshot.GetText(edit.Start, edit.End);
                    var row = new Grid { ColumnDefinitions = new("170,*,32,*"), Height = 27 };
                    Cell(0, $"{serverFiles[document.Uri].Name}:{edit.Start.Line + 1}:{edit.Start.Column + 1}", "Muted");
                    Cell(1, before, "Amber");
                    Cell(2, "\u2192", "Soft");
                    Cell(3, edit.Text, "Mint");
                    InspectionRows.Children.Add(row);

                    void Cell(int column, string text, string color)
                    {
                        var block = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
                        block.Bind(TextBlock.ForegroundProperty, block.GetResourceObservable(color));
                        Grid.SetColumn(block, column);
                        row.Children.Add(block);
                    }
                }
        }
        catch (Exception)
        {
            if (request == rename) RenameStatus.Text = "Rename unavailable";
        }
        finally
        {
            if (request == rename)
            {
                rename = null;
                PreviewButton.IsEnabled = true;
            }
        }
    }
}
