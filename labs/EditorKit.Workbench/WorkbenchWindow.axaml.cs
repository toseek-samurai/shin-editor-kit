using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Sql;
using EditorKit.TreeSitter;
using EditorKit.Web;
using EditorKit.Workspace;

namespace EditorKit.Workbench;

public sealed partial class WorkbenchWindow : Window
{
    private readonly EditorWorkspace project = new();
    private readonly TypeScriptLanguageService types = new(() => TypeScriptRuntime.CreateProvider());
    private readonly ContextKey<string> input = new("Invoice.Input");
    private readonly ContextKey<string> classes = new("theme.classes");
    private readonly WorkspaceDocument page, styles, query, contract;
    private bool contractReady;

    public WorkbenchWindow()
    {
        InitializeComponent();
        BuildGrammarExamples();
        OpenProject();
        var sql = SqlLanguage.Create(new Dictionary<string, string[]> { ["products"] = ["id", "price", "title"] });
        var web = new WebLanguages(JavaScriptLanguage.Create("sql", sql));
        var languages = new LanguageRegistry();
        var events = JavaScriptLanguage.CreateFunctionBody(new([new("event.type", "string")]));
        languages.Register("html", context => new WebLanguages(web.JavaScript, context.Get(classes)?.Split(' '), events).Html, ".html", ".htm");
        languages.Register("css", _ => web.Css, ".css");
        languages.Register("json", _ => web.Json, ".json");
        languages.Register("typescript", context =>
        {
            if (context.Get(input) is not { } json) return new();
            return types.CreateFunctionBody(new([new("input", "Invoice") { Required = true }]), new()
            {
                Schemas = new Dictionary<string, JsonElement> { ["Invoice"] = JsonElement.Parse(json) }
            });
        }, ".ts");

        page = Open("index.html", """
            <main id="store">
              <section class="product">
                <h1>Night collection</h1>
                <button class="buy" onclick="return event.type">Add to basket</button>
              </section>
            </main>

            <style>#store { display: grid; gap: 12px; }</style>

            <script type="module">
              const card = document.querySelector('.product');
              const minimum = 42;
              const items = sql`
                SELECT p.id, p.title, p.price
                FROM products p
                WHERE p.price > ${minimum}
              `;
            </script>

            <script type="application/json">{"pageSize": 20}</script>
            """, "html");
        styles = Open("theme.css", """
            .product {
              display: flex;
              flex-direction: column;
              gap: 16px;
              padding: 24px;
              background: #171a21;
              color: white;
            }

            .buy {
              border: none;
              border-radius: 6px;
              background: #4fd1b4;
              color: #20252e;
              padding: 10px;
            }
            """, "css");
        contract = Open("invoice.schema.json", """
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "name": { "type": "string" },
                "amount": { "type": "number" }
              },
              "required": ["name", "amount"]
            }
            """);
        query = Open("summary.ts", """
            const title = input.name.toUpperCase();
            const total = input.amount.toFixed(2);

            return {
              label: title,
              total,
              currency: "USD"
            };
            """);
        contract.Buffer.Changed += _ => RefreshSchema();
        foreach (var editor in new[] { LeftEditor, RightEditor })
        {
            editor.NavigationRequested += location =>
            {
                var buffer = editor.Document;
                var origin = Mode.SelectedIndex == 4 ? python?.Documents.FirstOrDefault(d => d.Buffer == buffer) :
                    new[] { invoice, pricing, page, styles }.FirstOrDefault(d => d.Buffer == buffer);
                var caret = editor.Caret;
                if (Navigate(location) && origin != null)
                    Navigation.Remember(Mode.SelectedIndex switch { 3 => modules, 4 => python!, _ => project },
                        new(origin.Uri.AbsoluteUri, caret));
            };
            editor.AnalysisChanged += (_, _) => { ShowStatus(); Navigation.RefreshProblems(); };
        }
        Mode.SelectionChanged += (_, _) => Switch();
        GrammarPicker.SelectionChanged += (_, _) => { if (Mode.SelectedIndex == 2) Switch(); };
        Closed += (_, _) =>
        {
            modules.Dispose();
            python?.Dispose();
            project.Dispose();
            foreach (var parser in parsers) parser.Dispose();
            types.Dispose();
        };
        RefreshSchema();
        Switch();

        WorkspaceDocument Open(string name, string source, string? kind = null)
        {
            var uri = new Uri("workspace://demo/" + name);
            var factory = languages.Resolve(uri);
            var doc = project.Open(uri, new(source), ctx => kind == null ? factory(ctx) :
                project.Symbols.Attach(uri, factory(ctx), WebSymbols.IsSimpleName));
            doc.LanguageChanged += language =>
            {
                if (LeftEditor.Document == doc.Buffer) LeftEditor.Language = language;
                if (RightEditor.Document == doc.Buffer) RightEditor.Language = language;
                if (kind != null && ReferenceEquals(project.Find(uri), doc)) _ = IndexAsync(doc, kind);
            };
            if (kind != null)
            {
                doc.Buffer.Changed += change => _ = IndexAsync(doc, kind);
                _ = IndexAsync(doc, kind);
            }
            return doc;
        }
    }

    private async Task IndexAsync(WorkspaceDocument doc, string kind)
    {
        var request = doc.Capture();
        try
        {
            await Task.Delay(80, request.Token);
            var items = await Task.Run(() => WebSymbols.Collect("demo", kind, request.Snapshot, request.Token), request.Token);
            if (doc.TryIndex(request, items) && kind == "css")
                project.Publish(classes, string.Join(' ', items.Where(i => i.Declaration && i.Symbol.Kind == "class")
                    .Select(i => i.Symbol.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
    }

    private void RefreshSchema()
    {
        var text = contract.Buffer.GetText();
        try { contractReady = text.Length <= 65536 && JsonElement.Parse(text).ValueKind == JsonValueKind.Object; }
        catch (JsonException) { contractReady = false; }
        project.Publish(input, contractReady ? text : null);
        ShowStatus();
    }

    private void Switch()
    {
        Navigation.Connect(null, null);
        activeEditor = null;
        GrammarPicker.IsVisible = Mode.SelectedIndex == 2;
        GrammarEngine.IsVisible = GrammarPicker.IsVisible &&
            SyntaxDocument.Supports(Path.GetExtension(examples[GrammarPicker.SelectedIndex].Uri.AbsolutePath));
        bool native = GrammarEngine.IsVisible && GrammarEngine.SelectedIndex == 0;
        LeftEditor.Margin = RightEditor.Margin = new Thickness(0, Mode.SelectedIndex is 0 or 3 or 4 || native ? 29 : 0, 0, 0);
        if (Mode.SelectedIndex == 4)
        {
            ShowBuffer(LeftEditor, checkout);
            ShowBuffer(RightEditor, rules);
            LeftName.Text = "checkout.py";
            RightName.Text = "pricing.py";
            LeftKind.Text = "Consumer";
            RightKind.Text = "Module";
            Activate(LeftEditor);
            ShowStatus();
            return;
        }
        if (Mode.SelectedIndex == 3)
        {
            ShowBuffer(LeftEditor, invoice);
            ShowBuffer(RightEditor, pricing);
            LeftName.Text = "invoice.ts";
            RightName.Text = "lib/pricing.ts";
            LeftKind.Text = "Consumer";
            RightKind.Text = "Export";
            Activate(LeftEditor);
            ShowStatus();
            return;
        }
        if (GrammarPicker.IsVisible)
        {
            var example = examples[GrammarPicker.SelectedIndex];
            ShowBuffer(LeftEditor, example);
            ShowBuffer(RightEditor, examples[^1]);
            LeftName.Text = example.Uri.Segments[^1];
            RightName.Text = "pipeline.yaml";
            LeftKind.Text = "";
            RightKind.Text = "YAML";
            if (native) Activate(LeftEditor);
            ShowStatus();
            return;
        }
        bool web = Mode.SelectedIndex == 0;
        ShowBuffer(LeftEditor, web ? page : query);
        ShowBuffer(RightEditor, web ? styles : contract);
        LeftName.Text = web ? "index.html" : "summary.ts";
        RightName.Text = web ? "theme.css" : "invoice.schema.json";
        LeftKind.Text = web ? "HTML" : "TypeScript";
        RightKind.Text = web ? "CSS" : "JSON Schema";
        if (web) Activate(LeftEditor);
        ShowStatus();
    }

    private static void ShowBuffer(CodeEditor editor, WorkspaceDocument doc)
    {
        editor.Language = null;
        editor.Document = doc.Buffer;
        editor.Language = doc.Language;
    }

    private void ShowStatus()
    {
        if (Mode.SelectedIndex == 4)
        {
            ContextName.Text = python?.IsConnected == true ? "Pyright / Tree-sitter" : "Offline / Tree-sitter";
            var current = (activeEditor ?? LeftEditor).Analysis;
            Status.Text = current == null ? "Analyzing..." :
                current.Diagnostics.FirstOrDefault()?.Message ?? "Python workspace";
            return;
        }
        if (Mode.SelectedIndex == 2)
        {
            var syntax = LeftEditor.Language?.Analyzer as SyntaxDocument;
            ContextName.Text = syntax == null ? "TextMate" : "Tree-sitter";
            Status.Text = LeftEditor.Analysis is not { } analysis ? "Loading grammar..." :
                analysis.Diagnostics.FirstOrDefault()?.Message ?? (syntax == null ? "Syntax highlighting" :
                $"{syntax.GetSymbols(LeftEditor.Document!.Snapshot).Length} declarations   /   {analysis.Folds.Length} folds");
            return;
        }
        bool web = Mode.SelectedIndex == 0;
        ContextName.Text = web ? "HTML / CSS / JS / SQL / JSON" :
            Mode.SelectedIndex == 3 ? ProjectStatus() : "TypeScript 7";
        var report = LeftEditor.Analysis;
        Status.Text = Mode.SelectedIndex == 1 && !contractReady ? "Input schema unavailable" :
            report == null ? "Analyzing..." :
            report.Diagnostics.Length > 0 ? report.Diagnostics[0].Message : "No issues";
    }

    private bool Navigate(DocumentLocation target)
    {
        var doc = Mode.SelectedIndex switch
        {
            3 => modules.Find(target.Uri),
            4 => python?.IsCurrent(target) == true ? python.Find(target.Uri) : null,
            _ => project.Find(target.Uri)
        };
        if (doc == null || doc.Buffer.Snapshot != target.Snapshot || !target.Span.Fits(target.Snapshot.Length)) return false;
        var editor = LeftEditor.Document == doc.Buffer ? LeftEditor : RightEditor.Document == doc.Buffer ? RightEditor : null;
        if (editor == null || !editor.Focus()) return false;
        editor.Select(target.Snapshot.GetPoint(target.Span.Start), target.Snapshot.GetPoint(target.Span.End));
        return true;
    }

    internal async Task SmokeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(40, token);
        }
        await Until(() => LeftEditor.Analysis?.Languages.Length >= 4 && RightEditor.Analysis != null);
        var markup = page.Buffer.Snapshot;
        var column = markup.GetPoint(markup.GetText().IndexOf("p.title", StringComparison.Ordinal) + 3);
        LeftEditor.Focus();
        LeftEditor.Select(column, column);
        await Navigation.ShowAsync(ProjectAction.Structure);
        if (!Navigation.Breadcrumb.Contains("sql", StringComparison.Ordinal) || Navigation.ResultCount < 6)
            throw new InvalidOperationException("Missing nested HTML, JS and SQL outline: " + Navigation.Breadcrumb);
        await Screenshot("web-structure");
        Navigation.Dismiss(true);
        var trail = Navigation.FindControl<StackPanel>("Crumbs")!;
        var sqlNode = trail.Children.OfType<Button>().Single(b => (b.Content as TextBlock)?.Text == "sql");
        sqlNode.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Until(() => LeftEditor.Caret == markup.GetPoint(LeftEditor.Analysis!.Languages.First(s => s.Name == "sql").Span.Start));
        await Navigation.MoveAsync(true);
        if (LeftEditor.Caret != column) throw new InvalidOperationException("Breadcrumb did not preserve origin.");
        await Navigation.ShowAsync(ProjectAction.Documentation);
        if (!Navigation.DocumentationText.Contains("title", StringComparison.Ordinal))
            throw new InvalidOperationException("Lost projected SQL column documentation.");
        await Screenshot("web-documentation");
        Navigation.Dismiss(true);
        var interpolation = markup.GetPoint(markup.GetText().IndexOf("minimum}", StringComparison.Ordinal) + 2);
        LeftEditor.Select(interpolation, interpolation);
        if (Navigation.Breadcrumb.Contains("sql", StringComparison.Ordinal) ||
            !Navigation.Breadcrumb.Contains("javascript", StringComparison.Ordinal))
            throw new InvalidOperationException("Interpolation attributed to SQL: " + Navigation.Breadcrumb);
        var location = page.Buffer.GetText().IndexOf("product", StringComparison.Ordinal);
        DocumentLocation? target = null;
        while (target == null)
        {
            await Task.Delay(50, token);
            target = (await page.Language.Navigation!.GetTargetsAsync(page.Buffer.Snapshot, location, token))?.ExternalDefinition;
        }
        Navigate(target);
        await Screenshot("web");
        await Navigation.ShowAsync(ProjectAction.References);
        if (Navigation.ResultCount == 0 || Navigation.Selected?.Text != page.Buffer.Snapshot)
            throw new InvalidOperationException("Missing HTML class usage.");
        await Screenshot("web-uses");
        Navigation.Dismiss(true);
        Navigation.StartRename();
        Navigation.FindControl<TextBox>("Filter")!.Text = "catalogItem";
        await Until(() => Navigation.ResultCount >= 3);
        await Screenshot("web-rename");
        if (!Navigation.ApplyReviewed() || !styles.Buffer.GetText().Contains(".catalogItem", StringComparison.Ordinal) ||
            !page.Buffer.GetText().Contains("querySelector('.catalogItem')", StringComparison.Ordinal))
            throw new InvalidOperationException("Web rename left one of the references unchanged.");
        page.Buffer.Undo();
        if (page.Buffer.IsModified || styles.Buffer.IsModified) throw new InvalidOperationException("Partial web undo.");
        await Until(() => page.Language.Navigation != null && LeftEditor.Analysis != null);
        var originalPage = page.Buffer.Snapshot;
        var theme = styles.Buffer;
        var before = page.Capture();
        theme.Replace(default, theme.End, theme.GetText().Replace(".product", ".card"));
        await Until(() => !before.IsCurrent(page));
        var suggestions = await page.Language.Completion!.CompleteAsync(new(originalPage, location), token);
        if (page.Buffer.Snapshot != originalPage || !suggestions.Any(i => i.Label == "card") ||
            suggestions.Any(i => i.Label == "product")) throw new InvalidOperationException("Stale CSS completion.");
        var changed = page.Capture();
        theme.Undo();
        await Until(() => !changed.IsCurrent(page));
        Mode.SelectedIndex = 1;
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0);
        var basis = query.Buffer.Snapshot;
        var schema = contract.Buffer;
        schema.Replace(default, schema.End, schema.GetText().Replace("name", "note"));
        await Until(() => LeftEditor.Analysis?.Diagnostics.Any(d => d.Code == "TS2339") == true);
        await Screenshot("contract");
        schema.Undo();
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0);
        if (query.Buffer.Snapshot != basis || schema.IsModified) throw new InvalidOperationException("Contract touched consumer.");
        Mode.SelectedIndex = 2;
        await Until(() => LeftEditor.Analysis?.Tokens.Length > 0 && RightEditor.Analysis?.Tokens.Length > 0);
        if (LeftEditor.Language?.Analyzer is not SyntaxDocument pythonSyntax || !LeftEditor.Analysis!.Diagnostics.IsEmpty)
            throw new InvalidOperationException("Native Python syntax unavailable.");
        await Screenshot("grammars");
        var catalog = examples[0].Buffer;
        var pythonPoint = new TextPoint(8, 8);
        LeftEditor.Focus();
        LeftEditor.Select(pythonPoint, pythonPoint);
        await Navigation.ShowAsync(ProjectAction.Structure);
        if (Navigation.Selected?.Name != "featured" || Navigation.ResultCount != 2)
            throw new InvalidOperationException("Missing Python declarations: " + Navigation.Breadcrumb);
        await Screenshot("syntax-structure");
        await Navigation.OpenAsync();
        if (LeftEditor.Anchor.Line != 7) throw new InvalidOperationException("Python symbol did not reveal its name.");
        int colon = catalog.GetLineLength(7);
        catalog.Replace(new(7, colon - 1), new(7, colon), "");
        await Until(() => Navigation.IssueCount > 0 && pythonSyntax.LastEdit?.OldLength == 1);
        var invalid = catalog.Snapshot;
        GrammarEngine.SelectedIndex = 1;
        await Until(() => LeftEditor.Analysis?.Tokens.Length > 0 && LeftEditor.Language?.Analyzer != pythonSyntax);
        if (catalog.Snapshot != invalid || Navigation.IsVisible) throw new InvalidOperationException("Grammar switch changed text or kept syntax tools.");
        await Screenshot("syntax-textmate");
        GrammarEngine.SelectedIndex = 0;
        await Until(() => Navigation.IssueCount > 0 && LeftEditor.Language?.Analyzer == pythonSyntax);
        await Navigation.ShowAsync(ProjectAction.Problems);
        await Screenshot("syntax-problems");
        if (Navigation.ResultCount != 1) throw new InvalidOperationException("Expected one local syntax problem.");
        await Navigation.OpenAsync();
        await Navigation.ShowActionsAsync();
        if (Navigation.ResultCount != 1 || catalog.Snapshot != invalid)
            throw new InvalidOperationException("Expected one reviewed Python correction.");
        await Screenshot("syntax-fix");
        if (!Navigation.ApplyReviewed()) throw new InvalidOperationException("Could not apply punctuation proposal.");
        await Until(() => pythonSyntax.LastEdit?.NewLength == 1 && Navigation.IssueCount == 0);
        catalog.Undo();
        await Until(() => Navigation.IssueCount == 1);
        catalog.Undo();
        await Until(() => pythonSyntax.LastEdit?.NewLength == 1 && Navigation.IssueCount == 0);
        if (catalog.IsModified) throw new InvalidOperationException("Undo lost on grammar change.");
        GrammarPicker.SelectedIndex = 1;
        await Until(() => LeftEditor.Analysis?.Tokens.Length > 0 && LeftEditor.Document == examples[1].Buffer);
        Mode.SelectedIndex = 3;
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0 && RightEditor.Analysis?.Diagnostics.Length == 0);
        var invoiceText = invoice.Buffer.Snapshot;
        var offset = invoiceText.GetText().LastIndexOf("amount", StringComparison.Ordinal);
        LeftEditor.Focus();
        var probe = invoiceText.GetPoint(invoiceText.GetText().IndexOf("\"USD\"", StringComparison.Ordinal) + 5);
        LeftEditor.Select(probe, probe);
        await Until(() => Navigation.HintCount > 0);
        var withHints = LeftEditor.CaretRect;
        if (LeftEditor.PointAt(withHints.Center) != probe)
            throw new InvalidOperationException("Hinted point did not round-trip.");
        var literal = new TextPoint(probe.Line, probe.Column - 5);
        LeftEditor.Select(literal, literal);
        var edge = LeftEditor.CaretRect;
        if (LeftEditor.PointAt(new(edge.X - 15, edge.Center.Y)) != literal)
            throw new InvalidOperationException("Inlay hit leaked into the document.");
        LeftEditor.Select(probe, probe);
        Navigation.SetHints(false);
        if (LeftEditor.Caret != probe || invoice.Buffer.Snapshot != invoiceText || LeftEditor.CaretRect.X >= withHints.X)
            throw new InvalidOperationException("Inlay mapping changed source or lost horizontal geometry.");
        Navigation.SetHints(true);
        var point = invoiceText.GetPoint(offset);
        LeftEditor.Select(point, point);
        await Until(() => Navigation.HintCount > 0);
        await Navigation.ShowAsync(ProjectAction.Structure);
        if (Navigation.ResultCount < 2) throw new InvalidOperationException("Missing TypeScript outline.");
        await Screenshot("project-structure");
        Navigation.Dismiss(true);
        await Navigation.ShowAsync(ProjectAction.Documentation);
        if (!Navigation.DocumentationText.Contains("amount", StringComparison.Ordinal))
            throw new InvalidOperationException("Missing TypeScript documentation.");
        await Screenshot("project-documentation");
        Navigation.Dismiss(true);
        await Navigation.ShowAsync(ProjectAction.Peek);
        if (Navigation.Selected?.Text != pricing.Buffer.Snapshot || LeftEditor.Caret != point)
            throw new InvalidOperationException("Peek moved the origin or lost its definition.");
        await Screenshot("project-peek");
        await Navigation.OpenAsync();
        if (RightEditor.Caret.Line != 3) throw new InvalidOperationException("Peek open missed the declaration.");
        await Navigation.MoveAsync(true);
        if (!LeftEditor.IsKeyboardFocusWithin || LeftEditor.Caret != point)
            throw new InvalidOperationException("Back missed the origin.");
        await Navigation.MoveAsync(false);
        if (!RightEditor.IsKeyboardFocusWithin) throw new InvalidOperationException("Forward missed the target.");
        await Navigation.ShowAsync(ProjectAction.Search);
        if (Navigation.ResultCount < 3) throw new InvalidOperationException("Missing project symbols.");
        await Screenshot("project-symbols");
        Navigation.Dismiss(true);
        var symbol = await invoice.Language.Navigation!.GetTargetsAsync(invoiceText, offset, token);
        if (symbol?.ExternalDefinition is not { } price || price.Uri != pricing.Uri)
            throw new InvalidOperationException("Missing TypeScript declaration.");
        var declaration = price.Snapshot.GetPoint(price.Span.Start);
        RightEditor.Select(declaration, declaration);
        Navigation.StartRename();
        Navigation.FindControl<TextBox>("Filter")!.Text = "subtotal";
        await Until(() => Navigation.ResultCount >= 2);
        await Screenshot("project-rename");
        if (invoice.Buffer.Snapshot != invoiceText || pricing.Buffer.Snapshot != price.Snapshot)
            throw new InvalidOperationException("Rename preview mutated source.");
        if (!Navigation.ApplyReviewed() || !invoice.Buffer.GetText().Contains("price.subtotal", StringComparison.Ordinal) ||
            !pricing.Buffer.GetText().Contains("subtotal: number", StringComparison.Ordinal))
            throw new InvalidOperationException("Project rename did not reach both editors.");
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0 && RightEditor.Analysis?.Diagnostics.Length == 0);
        await Screenshot("project-applied");
        invoice.Buffer.Undo();
        if (invoice.Buffer.IsModified || pricing.Buffer.IsModified) throw new InvalidOperationException("Partial project undo.");
        pricing.Buffer.Redo();
        if (!invoice.Buffer.IsModified || !pricing.Buffer.IsModified) throw new InvalidOperationException("Partial project redo.");
        pricing.Buffer.Undo();
        invoiceText = invoice.Buffer.Snapshot;
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0 && RightEditor.Analysis?.Diagnostics.Length == 0);
        var expr = pricing.Buffer.GetText().IndexOf("units * 25", StringComparison.Ordinal);
        RightEditor.Select(pricing.Buffer.Snapshot.GetPoint(expr), pricing.Buffer.Snapshot.GetPoint(expr + 10));
        await Navigation.ShowActionsAsync();
        if (Navigation.ResultCount == 0) throw new InvalidOperationException("No project code actions.");
        await Screenshot("project-actions");
        if (!Navigation.ApplyReviewed()) throw new InvalidOperationException("Project action not applied.");
        pricing.Buffer.Undo();
        if (pricing.Buffer.IsModified) throw new InvalidOperationException("Extraction did not undo.");
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0 && RightEditor.Analysis?.Diagnostics.Length == 0);
        await Screenshot("project");
        var library = pricing.Buffer;
        library.Replace(default, library.End, library.GetText().Replace("amount", "subtotal"));
        await Until(() => LeftEditor.Analysis?.Diagnostics.Any(d => d.Code == "TS2339") == true);
        if (invoice.Buffer.Snapshot != invoiceText || modules.IsCurrent(price))
            throw new InvalidOperationException("Stale TypeScript target.");
        Width = 840;
        Height = 540;
        await Screenshot("project-compact");
        await Navigation.ShowAsync(ProjectAction.Problems);
        if (Navigation.Selected?.Text != invoiceText || !Navigation.Selected.Name.Contains("TS2339", StringComparison.Ordinal))
            throw new InvalidOperationException("Missing dependent problem.");
        await Screenshot("project-problems");
        await Navigation.OpenAsync();
        if (LeftEditor.Anchor.Line != point.Line) throw new InvalidOperationException("Problem did not reveal source.");
        library.Undo();
        await Until(() => LeftEditor.Analysis?.Diagnostics.Length == 0);
        await Until(() => Navigation.IssueCount == 0);
        Mode.SelectedIndex = 2;
        GrammarPicker.SelectedIndex = 7;
        await Until(() => LeftEditor.Document == examples[7].Buffer && LeftEditor.Analysis?.Tokens.Length > 0);
        LeftEditor.Focus();
        LeftEditor.Select(new(8, 16), new(8, 16));
        await Navigation.ShowAsync(ProjectAction.Structure);
        if (Navigation.Selected?.Name != "Total" || !Navigation.Breadcrumb.Contains("Catalog / Total", StringComparison.Ordinal))
            throw new InvalidOperationException("C# structure lost nested method: " + Navigation.Breadcrumb);
        await Screenshot("syntax-compact");
        if (python != null) await CheckPythonAsync(Until, Screenshot, token);
        Console.WriteLine("Workspace smoke passed: CSS, contracts, TextMate, Tree-sitter, TS imports, navigation, diagnostics and Undo.");

        async Task Screenshot(string name)
        {
            await Task.Delay(120, token);
            Directory.CreateDirectory("artifacts/workbench");
            using var image = new RenderTargetBitmap(PixelSize.FromSize(Bounds.Size, 1));
            image.Render(this);
            image.Save($"artifacts/workbench/{name}.png", PngBitmapEncoderOptions.Default);
        }
    }
}
