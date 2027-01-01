using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Grammars;
using EditorKit.Insights;
using EditorKit.TreeSitter;
using EditorKit.Workspace;

namespace EditorKit.Workbench;

public sealed partial class WorkbenchWindow
{
    private readonly List<WorkspaceDocument> examples = [];
    private readonly List<SyntaxDocument> parsers = [];
    private readonly ContextKey<string> syntaxMode = new("Grammar.Provider");

    private void ActivateGrammar(CodeEditor editor)
    {
        var source = examples[GrammarPicker.SelectedIndex];
        if (source.Language.Analyzer is not SyntaxDocument parser) return;
        var doc = editor == LeftEditor ? source : examples[^1];
        Navigation.Connect(editor, new ProjectSession(source, doc.Uri.AbsoluteUri, doc.Uri.Segments[^1], "",
            (action, _, _) =>
            {
                if (action != ProjectAction.Search) return Task.FromResult(Array.Empty<ProjectHit>());
                var text = source.Buffer.Snapshot;
                return Task.FromResult(parser.GetSymbols(text).Select(symbol =>
                    new ProjectHit(source.Uri.AbsoluteUri, symbol.Name, symbol.Kind, text, symbol.Selection)).ToArray());
            },
            (key, expected) => FocusDocument(project.Find(new Uri(key)), expected))
            { LanguageId = editor == LeftEditor ? GrammarPicker.SelectedItem?.ToString() ?? "" : "YAML",
              Files = VisibleFiles, CanEdit = () => editor == LeftEditor });
    }

    private void BuildGrammarExamples()
    {
        var grammars = new GrammarCatalog();
        (string Name, string Extension, string Code)[] samples =
        [
            ("Python", ".py", """
                from dataclasses import dataclass

                @dataclass
                class Product:
                    title: str
                    price: float

                def featured(items: list[Product], limit=3):
                    active = [p for p in items if p.price > 0]
                    return sorted(active, key=lambda p: p.price)[:limit]

                items = [
                    Product("Moon", 42.50),
                    Product("Tide", 21.00),
                ]

                for item in featured(items):
                    print(f"{item.title}: {item.price:.2f}")
                """),
            ("Rust", ".rs", """
                #[derive(Debug)]
                struct Product {
                    title: String,
                    price: u32,
                }

                fn total(items: &[Product]) -> u32 {
                    items.iter().map(|item| item.price).sum()
                }
                """),
            ("Go", ".go", "package main\n\nimport \"fmt\"\n\nfunc main() {\n    fmt.Println(42)\n}"),
            ("Java", ".java", "record Product(String title, int price) {\n    boolean active() { return price > 0; }\n}"),
            ("Ruby", ".rb", "def total(items)\n  items.sum { |item| item.price }\nend\n\nputs total([])"),
            ("Lua", ".lua", "local prices = { 12, 42 }\nfor _, price in ipairs(prices) do\n  print(price)\nend"),
            ("C++", ".cpp", "#include <vector>\n\nint count(const std::vector<int>& items) {\n    return items.size();\n}"),
            ("C#", ".cs", """
                record Product(string Name, decimal Price);

                class Catalog
                {
                    public decimal Total(Product[] products)
                    {
                        decimal amount = 0;
                        foreach (var item in products)
                        {
                            amount += item.Price;
                        }
                        return amount;
                    }
                }
                """),
            ("TypeScript", ".ts", "type Product = { name: string; price: number };\n\nconst tax = (p: Product) => p.price * 0.15;"),
            ("YAML", ".yaml", """
                name: catalog
                version: 3

                stages:
                  - name: validate
                    enabled: true
                    timeout: 30
                  - name: transform
                    inputs:
                      - title
                      - price
                    options:
                      currency: "USD"
                      precision: 2
                """)
        ];
        foreach (var sample in samples)
        {
            var uri = new Uri("workspace://examples/" + (sample.Extension == ".yaml" ? "pipeline" : "catalog") + sample.Extension);
            var doc = new EditorDocument(sample.Code);
            var lexical = grammars.ForExtension(sample.Extension);
            if (!SyntaxDocument.Supports(sample.Extension))
            {
                examples.Add(project.Open(uri, doc, _ => lexical));
                continue;
            }
            var parser = new SyntaxDocument(doc, sample.Extension);
            parsers.Add(parser);
            var syntax = new EditorLanguage(parser);
            examples.Add(project.Open(uri, doc, ctx => ctx.Get(syntaxMode) == "lexical" ? lexical : syntax));
        }
        GrammarPicker.ItemsSource = samples.SkipLast(1).Select(s => s.Name).ToArray();
        GrammarPicker.SelectedIndex = 0;
        GrammarEngine.SelectionChanged += (_, _) =>
        {
            project.Publish(syntaxMode, GrammarEngine.SelectedIndex == 1 ? "lexical" : "syntax");
            if (Mode.SelectedIndex == 2) Switch();
        };
    }
}
