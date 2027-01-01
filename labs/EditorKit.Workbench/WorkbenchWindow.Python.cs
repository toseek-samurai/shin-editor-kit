using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Insights;
using EditorKit.Lsp;
using EditorKit.TreeSitter;
using EditorKit.Workspace;
using EditorKit.Workspace.Lsp;

namespace EditorKit.Workbench;

public sealed partial class WorkbenchWindow
{
    private LspProject? python;
    private WorkspaceDocument checkout = null!;
    private WorkspaceDocument rules = null!;

    internal void AttachPython(LspSession client, bool activate)
    {
        python = new(client, file =>
        {
            var syntax = new SyntaxDocument(file.Document, ".py");
            parsers.Add(syntax);
            return syntax;
        });
        checkout = Bind("checkout.py", LeftEditor);
        rules = Bind("pricing.py", RightEditor);
        PythonTab.IsVisible = true;
        SizeChanged += (_, _) => WorkspaceTitle.IsVisible = Bounds.Width >= 810;
        if (activate) Mode.SelectedIndex = 4;

        WorkspaceDocument Bind(string name, CodeEditor editor)
        {
            var doc = python.Documents.Single(d => d.Uri.Segments[^1] == name);
            doc.LanguageChanged += language =>
            {
                if (editor.Document == doc.Buffer) editor.Language = language;
            };
            return doc;
        }
    }

    private void ActivatePython(CodeEditor editor)
    {
        var project = python!;
        var file = editor == LeftEditor ? checkout : rules;
        Navigation.Connect(editor, new ProjectSession(project, file.Uri.AbsoluteUri, file.Uri.Segments[^1], "",
            (action, _, _) => Task.FromResult(action == ProjectAction.Search ? project.Declarations() : []),
            (key, expected) => FocusDocument(project.Find(new Uri(key)), expected), IsCurrent: project.IsCurrent)
            { LanguageId = "Python", Files = VisibleFiles, CanEdit = () => project.IsConnected,
                ApplyRename = project.TryApplyRename });
        ShowStatus();
    }

    private async Task CheckPythonAsync(Func<Func<bool>, Task> until, Func<string, Task> screenshot, CancellationToken token)
    {
        Mode.SelectedIndex = 4;
        var source = checkout.Buffer;
        var original = source.Snapshot;
        TextPoint Point(string marker) => original.GetPoint(original.GetText().IndexOf(marker, StringComparison.Ordinal));
        var call = Point("unit_price(quantity)");
        var missing = Point("volume_discount");
        bool Undefined() => LeftEditor.Analysis?.Diagnostics.Any(d => d.Code == "reportUndefinedVariable") == true;
        bool Confirmed() => LeftEditor.Language?.Analyzer is IVersionedDiagnostics diagnostics &&
            diagnostics.GetDiagnostics(source.Snapshot) is { IsDefault: false, IsEmpty: true } &&
            LeftEditor.Analysis?.Diagnostics.IsEmpty == true;
        await until(() => Undefined() && RightEditor.Analysis?.Tokens.Length > 0);
        LeftEditor.Focus();
        LeftEditor.Select(call, call);
        await Navigation.ShowAsync(ProjectAction.Peek);
        if (Navigation.Selected?.Text != rules.Buffer.Snapshot || LeftEditor.Caret != call)
            throw new InvalidOperationException("Pyright did not resolve the imported function.");
        await screenshot("python-peek-compact");
        Navigation.Dismiss(true);
        LeftEditor.NavigateSymbol();
        await until(() => RightEditor.IsFocused && RightEditor.SelectedText == "unit_price");
        await Navigation.ShowAsync(ProjectAction.References);
        if (Navigation.ResultCount != 2 || Navigation.Selected?.Text != original)
            throw new InvalidOperationException("Missing Python references in checkout.");
        await screenshot("python-references");
        Navigation.Dismiss(true);
        await Navigation.MoveAsync(true);
        if (LeftEditor.Caret != call || !LeftEditor.IsFocused)
            throw new InvalidOperationException("Python F12 lost the navigation origin.");

        Width = 1130;
        Height = 670;
        LeftEditor.Select(missing, missing);
        await Navigation.ShowActionsAsync();
        if (Navigation.ResultCount != 1 || source.Snapshot != original)
            throw new InvalidOperationException("Expected an explicit auto-import review.");
        await screenshot("python-import");
        var context = checkout.Capture();
        rules.Buffer.Replace(default, default, "# working copy\n");
        if (context.IsCurrent(checkout) || Navigation.ApplyReviewed() || source.Snapshot != original)
            throw new InvalidOperationException("Stale import review survived a dependency edit.");
        rules.Buffer.Undo();
        await until(() => LeftEditor.Analysis?.Tokens.Length > 0 && RightEditor.Analysis?.Tokens.Length > 0);
        LeftEditor.Focus();
        LeftEditor.Select(missing, missing);
        await Navigation.ShowActionsAsync();
        if (!Navigation.ApplyReviewed() || source.GetLine(0) != "from pricing import unit_price, volume_discount")
            throw new InvalidOperationException("Reviewed import did not extend the existing statement.");
        await until(Confirmed);
        var result = await checkout.Language.Navigation!.GetTargetsAsync(source.Snapshot, source.Snapshot.GetOffset(missing),
            SymbolQuery.Definition, token);
        if (result?.ExternalDefinition is not { } hit || !python!.IsCurrent(hit) || hit.Uri != rules.Uri)
            throw new InvalidOperationException("Imported symbol did not resolve in the current workspace.");
        await screenshot("python-resolved");
        var accepted = source.Snapshot;
        rules.Buffer.Replace(new(7, 4), new(7, 19), "volume_rebate");
        await until(() => LeftEditor.Analysis?.Diagnostics.Any(d => d.Code == "reportAttributeAccessIssue") == true);
        if (source.Snapshot != accepted || python.IsCurrent(hit))
            throw new InvalidOperationException("A dependency changed the consumer or left a stale definition.");
        await screenshot("python-dependency");
        rules.Buffer.Undo();
        await until(Confirmed);
        if (source.Snapshot != accepted) throw new InvalidOperationException("Dependency Undo touched its consumer.");
        source.Undo();
        await until(Undefined);
        if (source.IsModified || source.GetText() != original.GetText() || rules.Buffer.IsModified)
            throw new InvalidOperationException("Python smoke did not restore the buffers.");
        Console.WriteLine("Pyright passed: definition, back, two references, stale review, auto-import, dependency diagnostics and undo.");
    }
}
