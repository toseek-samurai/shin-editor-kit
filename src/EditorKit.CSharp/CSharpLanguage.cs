using System.Collections.Immutable;
using System.Globalization;
using EditorKit.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Diagnostic = EditorKit.Core.Diagnostic;
using DiagnosticSeverity = EditorKit.Core.DiagnosticSeverity;
using SyntaxToken = EditorKit.Core.SyntaxToken;

namespace EditorKit.CSharp;

/// <summary>Host-approved destination. URI is an opaque identity, never a request to read a file.</summary>
public sealed record CSharpBuffer(SyntaxTree Tree, Uri Uri, TextSnapshot Snapshot);

/// <summary>Roslyn-backed C# editing. The adapter never emits code or runs analyzers, builds or generators.</summary>
public sealed partial class CSharpLanguage : ILanguageAnalyzer, ICompletionProvider, ISignatureHelpProvider,
    ISymbolNavigationProvider, IEditorFormatter
{
    private const int MaxLength = 262_144;
    private static readonly Lazy<CSharpCompilation> Standalone = new(DefaultCompilation);
    private readonly CSharpCompilation? project;
    private readonly SyntaxTree? original;
    private ImmutableArray<CSharpBuffer> peers = [];
    private readonly LanguageRevisionCache<Revision> cache;

    private sealed record Revision(CompilationUnitSyntax Root, SemanticModel Model)
    {
        public LanguageAnalysis? Analysis;
    }

    private CSharpLanguage(CSharpCompilation? project, SyntaxTree? original)
    {
        this.project = project;
        this.original = original;
        cache = new(Parse);
    }

    /// <summary>Use a small local reference set, or bind against a host-supplied immutable project.
    /// Supply the original tree to replace that file rather than adding a duplicate declaration.</summary>
    public static EditorLanguage Create(CSharpCompilation? compilation = null, SyntaxTree? document = null)
    {
        if (document is not null && compilation?.ContainsSyntaxTree(document) != true)
            throw new ArgumentException("The source tree must belong to the supplied compilation.", nameof(document));
        var adapter = new CSharpLanguage(compilation, document);
        return new(adapter, adapter) { Signatures = adapter, Navigation = adapter, Formatter = adapter };
    }

    /// <summary>Bind one project revision to explicitly exposed peer buffers. Recreate for project changes.
    /// Trees and snapshots must contain identical text. No paths are opened or inferred.</summary>
    public static EditorLanguage CreateProject(CSharpCompilation compilation, SyntaxTree document,
        params ReadOnlySpan<CSharpBuffer> peers)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(document);
        if (!compilation.ContainsSyntaxTree(document) || peers.Length > 31)
            throw new ArgumentException("Expected a project member and at most 31 peers.");
        var trees = new HashSet<SyntaxTree> { document };
        var uris = new HashSet<Uri>();
        foreach (var peer in peers)
        {
            if (!peer.Uri.IsAbsoluteUri || !uris.Add(peer.Uri) || !trees.Add(peer.Tree) ||
                !compilation.ContainsSyntaxTree(peer.Tree) || peer.Snapshot.Length > MaxLength ||
                peer.Tree.Length != peer.Snapshot.Length || peer.Tree.GetText().ToString() != peer.Snapshot.GetText())
                throw new ArgumentException("Expected unique, current project buffers.", nameof(peers));
        }
        var adapter = new CSharpLanguage(compilation, document) { peers = [.. peers] };
        return new(adapter, adapter) { Signatures = adapter, Navigation = adapter, Formatter = adapter };
    }

    /// <inheritdoc/>
    public ValueTask<string?> FormatAsync(FormatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Range.Length > MaxLength) return default;
        var text = request.GetText();
        var options = original?.Options as CSharpParseOptions;
        var root = CSharpSyntaxTree.ParseText(text, options, cancellationToken: cancellationToken)
            .GetCompilationUnitRoot(cancellationToken);
        if (root.ContainsDiagnostics || root.ContainsDirectives) return default;
        var replacement = root.NormalizeWhitespace(new string(' ', request.TabSize), request.NewLine).ToFullString();
        if ((text.EndsWith('\n') || text.EndsWith('\r')) && !replacement.EndsWith(request.NewLine, StringComparison.Ordinal))
            replacement += request.NewLine;
        var formatted = CSharpSyntaxTree.ParseText(replacement, options, cancellationToken: cancellationToken);
        if (!SyntaxFactory.AreEquivalent(root, formatted.GetRoot(cancellationToken))) return default;
        return new(replacement);
    }

    private static CSharpCompilation DefaultCompilation()
    {
        string core = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(core))
            throw new InvalidOperationException("Supply a CSharpCompilation with in-memory metadata references.");
        var paths = new[] { core, typeof(Console).Assembly.Location, typeof(Enumerable).Assembly.Location,
            Path.Combine(Path.GetDirectoryName(core)!, "System.Runtime.dll") };
        return CSharpCompilation.Create("EditorBuffer",
            references: paths.Distinct().Select(path => MetadataReference.CreateFromFile(path)),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false));
    }

    private Revision? Get(TextSnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return snapshot.Length > MaxLength ? null : cache.Get(snapshot, token);
    }

    private Revision Parse(TextSnapshot snapshot, CancellationToken token)
    {
        var compilation = project ?? Standalone.Value;
        var options = (CSharpParseOptions?)original?.Options ??
                      (CSharpParseOptions?)compilation.SyntaxTrees.FirstOrDefault()?.Options;
        var tree = CSharpSyntaxTree.ParseText(snapshot.GetText(), options, original?.FilePath ?? "Buffer.cs",
            cancellationToken: token);
        var root = tree.GetCompilationUnitRoot(token);
        if (project is null && root.Members.Any(m => m is GlobalStatementSyntax))
            compilation = compilation.WithOptions(compilation.Options.WithOutputKind(OutputKind.ConsoleApplication));
        compilation = original is null ? compilation.AddSyntaxTrees(tree) : compilation.ReplaceSyntaxTree(original, tree);
        return new(root, compilation.GetSemanticModel(tree));
    }

    /// <inheritdoc/>
    public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        var revision = Get(snapshot, cancellationToken);
        if (revision is null)
            return new(new LanguageAnalysis { Diagnostics = [new(default, "C# analysis size limit reached.",
                DiagnosticSeverity.Information) { Code = "csharp.limit" }] });
        lock (revision)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(revision.Analysis ??= Analyze(revision, snapshot, cancellationToken));
        }
    }

    private static LanguageAnalysis Analyze(Revision revision, TextSnapshot snapshot, CancellationToken token)
    {
        var marks = ImmutableArray.CreateBuilder<SyntaxToken>();
        var folds = ImmutableArray.CreateBuilder<FoldRange>();
        var (root, model) = revision;
        foreach (var item in root.DescendantTokens())
        {
            token.ThrowIfCancellationRequested();
            if (item.IsMissing) continue;
            var kind = item.Kind();
            if (item.IsKind(SyntaxKind.IdentifierToken))
            {
                var symbol = Symbol(model, item, token);
                TokenKind? role = symbol switch
                {
                    ITypeSymbol or INamespaceSymbol => TokenKind.Type,
                    IMethodSymbol => TokenKind.Function,
                    IPropertySymbol or IEventSymbol => TokenKind.Property,
                    IParameterSymbol => TokenKind.Parameter,
                    ILocalSymbol or IFieldSymbol => TokenKind.Variable,
                    _ when item.ValueText == "var" => TokenKind.Keyword,
                    _ => null
                };
                if (role is { } color)
                    marks.Add(new(Span(item.Span), color, symbol?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            }
            else if (SyntaxFacts.IsKeywordKind(kind)) marks.Add(new(Span(item.Span), TokenKind.Keyword));
            else if (kind == SyntaxKind.NumericLiteralToken) marks.Add(new(Span(item.Span), TokenKind.Number));
            else if (kind is SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or
                SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken or
                SyntaxKind.MultiLineRawStringLiteralToken)
                marks.Add(new(Span(item.Span), TokenKind.String));

            if (kind == SyntaxKind.OpenBraceToken && item.Parent is { } container)
            {
                var closing = container.GetLastToken();
                if (!closing.IsKind(SyntaxKind.CloseBraceToken)) continue;
                int first = snapshot.GetPoint(item.SpanStart).Line;
                int last = snapshot.GetPoint(closing.SpanStart).Line;
                if (last > first + 1) folds.Add(new(first, last));
            }
        }
        foreach (var trivia in root.DescendantTrivia())
            if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
                SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia)
                marks.Add(new(Span(trivia.Span), TokenKind.Comment));

        var problems = model.GetDiagnostics(cancellationToken: token)
            .Where(d => d.Location.SourceTree == model.SyntaxTree && !d.IsSuppressed &&
                        d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Hidden)
            .OrderBy(d => d.Location.SourceSpan.Start).Take(200)
            .Select(d => new Diagnostic(Span(d.Location.SourceSpan), d.GetMessage(CultureInfo.InvariantCulture),
                d.Severity switch
                {
                    Microsoft.CodeAnalysis.DiagnosticSeverity.Error => DiagnosticSeverity.Error,
                    Microsoft.CodeAnalysis.DiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
                    _ => DiagnosticSeverity.Information
                }) { Code = d.Id });
        token.ThrowIfCancellationRequested();
        return new() { Tokens = [.. marks.OrderBy(t => t.Span.Start)], Diagnostics = [.. problems], Folds = folds.ToImmutable() };
    }

    private static TextSpan Span(Microsoft.CodeAnalysis.Text.TextSpan span) => new(span.Start, span.Length);

    private static ISymbol? Symbol(SemanticModel model, Microsoft.CodeAnalysis.SyntaxToken token, CancellationToken ct)
    {
        if (token.Parent is SimpleNameSyntax name) return model.GetSymbolInfo(name, ct).Symbol;
        if (token.Parent is null) return null;
        var declared = model.GetDeclaredSymbol(token.Parent, ct);
        return declared?.Locations.Any(l => l.SourceTree == model.SyntaxTree && l.SourceSpan == token.Span) == true
            ? declared : null;
    }
}
