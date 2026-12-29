using EditorKit.Core;
using EditorKit.CSharp;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;

namespace EditorKit.Tests;

public sealed class CSharpTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private const string Example = """
        public class Cart
        {
            public int Sum(int count, int price) => count * price;
            public int Tax(int count) => count / 2;
            public int Cost() => Sum(2, 9);
        }
        """;

    [Fact]
    public async Task RegisteredRoslynPeersAreBoundToExactProjectText()
    {
        const string first = "class Counter { public int Count; int X() => Count; }";
        const string second = "class B { int Get(Counter a) => a.Count; }";
        var file = CSharpSyntaxTree.ParseText(first, cancellationToken: Stop);
        var current = CSharpSyntaxTree.ParseText(second, cancellationToken: Stop);
        var project = CSharpCompilation.Create("Counters", [file, current],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var external = new EditorDocument(first);
        var buffer = new CSharpBuffer(file, new Uri("memory://project/counter.cs"), external.Snapshot);
        var language = CSharpLanguage.CreateProject(project, current, buffer);
        var view = new EditorDocument(second).Snapshot;
        var targets = await language.Navigation!.GetTargetsAsync(view,
            second.LastIndexOf("Count", StringComparison.Ordinal), Stop);
        Assert.Equal(first.IndexOf("Count;", StringComparison.Ordinal), targets!.ExternalDefinition!.Span.Start);
        Assert.Same(external.Snapshot, Assert.Single(targets.ExternalReferences).Snapshot);
        external.Replace(default, default, " ");
        Assert.NotSame(external.Snapshot, targets.ExternalDefinition.Snapshot);
        Assert.Throws<ArgumentException>(() => CSharpLanguage.CreateProject(project, current,
            buffer with { Snapshot = external.Snapshot }));
    }

    [Fact]
    public async Task Project_symbols_and_diagnostics_apply_only_to_the_edited_tree()
    {
        var code = CSharpSyntaxTree.ParseText("class External { public string Title => \"Hello\"; }", cancellationToken: Stop);
        var editable = CSharpSyntaxTree.ParseText("class View { External x; }", cancellationToken: Stop);
        var project = CSharpCompilation.Create("Project", [code, editable],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var language = CSharpLanguage.Create(project, editable);
        var snapshot = new EditorDocument("class View { string Read(External input) => input.Title; }").Snapshot;
        var result = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.Empty(result.Diagnostics);
        int title = snapshot.GetText().IndexOf("Title", StringComparison.Ordinal);
        Assert.Contains(result.Tokens, t => t.Span.Start == title && t.Kind == TokenKind.Property);
        var targets = await language.Navigation!.GetTargetsAsync(snapshot, title, Stop);
        Assert.Null(targets!.Definition);
        Assert.Single(targets.References);
        var missing = await CSharpLanguage.Create().Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.Contains(missing.Diagnostics, d => d.Code == "CS0246");
        Assert.Throws<ArgumentException>(() => CSharpLanguage.Create(project, CSharpSyntaxTree.ParseText("", cancellationToken: Stop)));
    }

    [Fact]
    public async Task Highlights_symbols_and_navigates_by_identity()
    {
        var language = CSharpLanguage.Create();
        var snapshot = new EditorDocument(Example).Snapshot;
        var result = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.Empty(result.Diagnostics);
        Assert.Single(result.Folds);
        int declaration = Example.IndexOf("count", StringComparison.Ordinal);
        int reference = Example.IndexOf("count *", StringComparison.Ordinal);
        Assert.Contains(result.Tokens, t => t.Span.Start == declaration && t.Kind == TokenKind.Parameter);
        var targets = await language.Navigation!.GetTargetsAsync(snapshot, reference + 2, Stop);
        Assert.Equal(new TextSpan(declaration, 5), targets!.Definition);
        Assert.Equal(new TextSpan(reference, 5), Assert.Single(targets.References));
        var signature = await language.Signatures!.GetSignatureAsync(snapshot, Example.IndexOf("9);", StringComparison.Ordinal), Stop);
        Assert.NotNull(signature);
        var range = signature.ActiveParameter!.Value;
        Assert.Equal("price", signature.Label[range.Start..range.End]);
    }

    [Fact]
    public async Task Completion_obeys_receiver_access_and_replaces_the_full_identifier()
    {
        var source = Example + "\nclass Shop { int Bill(Cart c) => c.Sux(2, 3); }";
        int at = source.IndexOf("Sux", StringComparison.Ordinal);
        using var session = new EditorSession(new(source));
        var language = CSharpLanguage.Create();
        var snapshot = session.Document.Snapshot;
        var diagnostics = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "CS1061" && d.Span.Start == at);
        var request = new CompletionRequest(snapshot, at + 2);
        var items = await language.Completion!.CompleteAsync(request, Stop);
        var sum = Assert.Single(items, i => i.Label == "Sum");
        Assert.Equal(new TextSpan(at, 3), sum.Replacement);
        session.MoveTo(snapshot.GetPoint(at + 2));
        Assert.True(request.TryApply(session, sum));
        Assert.Empty((await language.Analyzer.AnalyzeAsync(session.Document.Snapshot, Stop)).Diagnostics);
        session.Undo();
        Assert.Equal(source, session.Document.GetText());
        Assert.False(request.TryApply(session, sum));
    }

    [Fact]
    public async Task The_active_parameter_follows_named_arguments_and_nested_calls()
    {
        var lang = CSharpLanguage.Create();
        var code = Example.Replace("Sum(2, 9)", "Sum(price: Tax(2), count: 9)");
        var snapshot = new EditorDocument(code).Snapshot;
        var help = await lang.Signatures!.GetSignatureAsync(snapshot, code.IndexOf("9);", StringComparison.Ordinal), Stop);
        var part = help!.ActiveParameter!.Value;
        Assert.Equal("count", help.Label[part.Start..part.End]);
        var comment = new EditorDocument("// top-level comment\nCart cart = new();").Snapshot;
        Assert.Empty(await lang.Completion!.CompleteAsync(new(comment, 7), Stop));
        Assert.Null(await lang.Navigation!.GetTargetsAsync(comment, 7, Stop));
    }

    [Fact]
    public async Task No_suggestions_in_comments_and_limits_are_explicit()
    {
        var language = CSharpLanguage.Create();
        var input = new EditorDocument(Example + "\n// Cart.").Snapshot;
        Assert.Empty(await language.Completion!.CompleteAsync(new(input, input.Length), Stop));
        var large = new EditorDocument(new string(' ', 262145)).Snapshot;
        Assert.Equal("csharp.limit", Assert.Single((await language.Analyzer!.AnalyzeAsync(large, Stop)).Diagnostics).Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await language.Navigation!.GetTargetsAsync(input, 0, new CancellationToken(true)));
    }
}
