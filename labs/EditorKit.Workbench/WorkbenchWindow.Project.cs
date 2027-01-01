using EditorKit.TypeScriptProjects;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Insights;
using EditorKit.Workspace;

namespace EditorKit.Workbench;

public sealed partial class WorkbenchWindow
{
    private readonly TypeScriptProject modules = new();
    private WorkspaceDocument invoice = null!;
    private WorkspaceDocument pricing = null!;
    private CodeEditor? activeEditor;

    private string ProjectStatus()
    {
        if (modules.Dependencies is not { } data) return "TypeScript project";
        if (data.Imports.Any(i => i.Target == null)) return "Unresolved import";
        if (data.Graph.IsCyclic(invoice.Uri)) return "Circular import";
        var targets = data.Graph[invoice.Uri];
        if (targets.Count == 0) return "No imports";
        var paths = targets.Select(uri => invoice.Uri.MakeRelativeUri(uri).ToString()).Order(StringComparer.Ordinal);
        return $"{invoice.Uri.Segments.Last()}  →  {string.Join(", ", paths)}";
    }

    private void OpenProject()
    {
        LeftEditor.GotFocus += (_, _) => Activate(LeftEditor);
        RightEditor.GotFocus += (_, _) => Activate(RightEditor);
        AddHandler(KeyDownEvent, (_, e) => Navigation.HandleKey(e), global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
        pricing = modules.Open("lib/pricing.ts", new("""
            export type Currency = "USD" | "EUR";

            export interface Price {
              amount: number;
              currency: Currency;
            }

            export function quote(
              units: number,
              currency: Currency
            ): Price {
              return {
                amount: units * 25,
                currency
              };
            }
            """));
        invoice = modules.Open("invoice.ts", new("""
            import { quote } from "./lib/pricing";
            import type { Price } from "./lib/pricing";

            export function invoice(units: number) {
              const price: Price = quote(units, "USD");

              return {
                currency: price.currency,
                total: price.amount.toFixed(2)
              };
            }
            """));
        invoice.LanguageChanged += language =>
        {
            if (LeftEditor.Document == invoice.Buffer) LeftEditor.Language = language;
        };
        pricing.LanguageChanged += language =>
        {
            if (RightEditor.Document == pricing.Buffer) RightEditor.Language = language;
        };
    }

    private void Activate(CodeEditor editor)
    {
        if (activeEditor == editor) return;
        activeEditor = editor;
        if (Mode.SelectedIndex == 4)
        {
            ActivatePython(editor);
            return;
        }
        if (Mode.SelectedIndex == 2)
        {
            ActivateGrammar(editor);
            return;
        }
        if (Mode.SelectedIndex == 0)
        {
            var web = editor == LeftEditor ? page : styles;
            Navigation.Connect(editor, new ProjectSession(project, web.Uri.AbsoluteUri, web.Uri.Segments[^1], "",
                (action, _, _) => Task.FromResult(action == ProjectAction.Search ? project.Symbols.Declarations("", 2048) : []),
                (key, expected) => FocusDocument(project.Find(new Uri(key)), expected), IsCurrent: project.Symbols.IsCurrent)
                { LanguageId = web == page ? "HTML" : "CSS", Files = VisibleFiles,
                    CanEdit = () => true, ApplyRename = preview => project.TryApplyRename(preview) });
            return;
        }
        if (Mode.SelectedIndex != 3) return;
        var doc = editor == LeftEditor ? invoice : pricing;
        Navigation.Connect(editor, new ProjectSession(modules, doc.Uri.AbsoluteUri, doc.Uri.Segments[^1], "TypeScript project",
            async (action, _, token) =>
            {
                if (action == ProjectAction.Search) return await modules.SymbolsAsync(token);
                if (action is not (ProjectAction.Uses or ProjectAction.UsedBy) ||
                    await modules.DependenciesAsync(token) is not { } data) return [];
                var paths = data.Graph.Traverse(doc.Uri, action == ProjectAction.UsedBy);
                return [.. paths.Distances.OrderBy(p => p.Value).Select(pair =>
                    new ProjectHit(pair.Key.AbsoluteUri, pair.Key.Segments[^1],
                        string.Join(" -> ", paths.PathTo(pair.Key).Select(uri => uri.Segments[^1])), modules.Find(pair.Key)?.Buffer.Snapshot))];
            },
            (key, expected) => FocusDocument(modules.Find(new Uri(key)), expected),
            () => modules.Dependencies is { } data ? (data.Graph[doc.Uri].Count, data.Graph.UsedBy(doc.Uri).Count) : null,
            modules.IsCurrent) { LanguageId = "TypeScript", Files = VisibleFiles,
                CanEdit = () => true, ApplyRename = modules.TryApplyRename });
    }

    private IEnumerable<ProjectFile> VisibleFiles()
    {
        foreach (var editor in new[] { LeftEditor, RightEditor })
        {
            var file = Mode.SelectedIndex switch
            {
                0 => editor == LeftEditor ? page : styles,
                2 => editor == LeftEditor ? examples[GrammarPicker.SelectedIndex] : examples[^1],
                4 => editor == LeftEditor ? checkout : rules,
                _ => editor == LeftEditor ? invoice : pricing
            };
            if (file == null || editor.Document != file.Buffer) continue;
            var issues = editor.Analysis?.Diagnostics.Select(d => new ProjectIssue(d.Message, d.Severity, d.Span, d.Code));
            yield return new(file.Uri.AbsoluteUri, file.Uri.Segments[^1], file.Buffer.Snapshot, editor.Language, issues);
        }
    }

    private Task<bool> FocusDocument(WorkspaceDocument? next, TextSnapshot? expected)
    {
        if (next == null || expected != null && expected != next.Buffer.Snapshot) return Task.FromResult(false);
        var target = next.Buffer == LeftEditor.Document ? LeftEditor : next.Buffer == RightEditor.Document ? RightEditor : null;
        return Task.FromResult(target?.Focus() == true);
    }
}
