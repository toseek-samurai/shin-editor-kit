using System.Collections.Immutable;
using EditorKit.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EditorKit.CSharp;

public sealed partial class CSharpLanguage
{
    /// <inheritdoc/>
    public bool IsTrigger(char typed) => typed == '.';

    /// <inheritdoc/>
    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        var offset = request.Offset;
        if ((uint)offset > request.Snapshot.Length || Get(request.Snapshot, cancellationToken) is not { } revision)
            return new(ImmutableArray<CompletionItem>.Empty);
        var (root, model) = revision;
        var left = root.FindToken(Math.Max(0, offset - 1));
        var replacement = new TextSpan(offset, 0);
        string prefix = "";
        if (left.IsKind(SyntaxKind.IdentifierToken) && left.SpanStart < offset && left.Span.End >= offset)
        {
            replacement = Span(left.Span);
            prefix = left.Text[..(offset - left.SpanStart)].TrimStart('@');
            left = left.GetPreviousToken();
        }
        else if (offset > 0 && (InComment(root, offset) || left.Parent is LiteralExpressionSyntax &&
                     left.Span.End >= offset || left.IsKind(SyntaxKind.InterpolatedStringTextToken)))
            return new(ImmutableArray<CompletionItem>.Empty);

        INamespaceOrTypeSymbol? container = null;
        bool staticOnly = false;
        if (left.IsKind(SyntaxKind.DotToken))
        {
            if (left.Parent is not MemberAccessExpressionSyntax access)
                return new(ImmutableArray<CompletionItem>.Empty);
            var target = model.GetSymbolInfo(access.Expression, cancellationToken).Symbol;
            staticOnly = target is INamedTypeSymbol or INamespaceSymbol;
            container = target as INamespaceOrTypeSymbol ?? model.GetTypeInfo(access.Expression, cancellationToken).Type;
            if (container is null or IErrorTypeSymbol) return new(ImmutableArray<CompletionItem>.Empty);
        }

        var names = new Dictionary<string, CompletionItem>(StringComparer.Ordinal);
        foreach (var symbol in model.LookupSymbols(offset, container, includeReducedExtensionMethods: container is not null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!symbol.CanBeReferencedByName || symbol.IsImplicitlyDeclared ||
                !symbol.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                symbol is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.ReducedExtension or MethodKind.LocalFunction) } ||
                container is ITypeSymbol && symbol is not ITypeSymbol && staticOnly != symbol.IsStatic ||
                !staticOnly && container is ITypeSymbol && symbol is ITypeSymbol ||
                names.ContainsKey(symbol.Name)) continue;
            string insert = SyntaxFacts.GetKeywordKind(symbol.Name) == SyntaxKind.None ? symbol.Name : "@" + symbol.Name;
            names.Add(symbol.Name, new(symbol.Name, replacement, insert, symbol.Kind.ToString(),
                symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            if (names.Count == 512) break;
        }
        return new(names.Values.OrderByDescending(i => i.Label.StartsWith(prefix, StringComparison.Ordinal))
            .ThenBy(i => i.Label, StringComparer.Ordinal).Take(100).ToImmutableArray());
    }

    private static bool InComment(CompilationUnitSyntax root, int offset) =>
        root.FindTrivia(offset - 1).Kind() is SyntaxKind.SingleLineCommentTrivia or
            SyntaxKind.MultiLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia or
            SyntaxKind.MultiLineDocumentationCommentTrivia;

    /// <inheritdoc/>
    public ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken)
    {
        if ((uint)offset > snapshot.Length || Get(snapshot, cancellationToken) is not { } revision) return default;
        var (root, model) = revision;
        var list = root.FindToken(Math.Max(0, offset - 1)).Parent?.AncestorsAndSelf().OfType<ArgumentListSyntax>()
            .FirstOrDefault(l => l.OpenParenToken.Span.End <= offset &&
                (l.CloseParenToken.IsMissing || offset <= l.CloseParenToken.SpanStart));
        if (list?.Parent is not (InvocationExpressionSyntax or ObjectCreationExpressionSyntax)) return default;
        var info = model.GetSymbolInfo(list.Parent, cancellationToken);
        var method = info.Symbol as IMethodSymbol ??
            (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] as IMethodSymbol : null);
        if (method is null) return default;
        int index = list.Arguments.GetSeparators().Count(s => s.SpanStart < offset);
        if (index < list.Arguments.Count && list.Arguments[index].NameColon is { } named)
            index = method.Parameters.IndexOf(method.Parameters.FirstOrDefault(p => p.Name == named.Name.Identifier.ValueText)!);
        if (index >= method.Parameters.Length && method.Parameters.LastOrDefault()?.IsParams == true)
            index = method.Parameters.Length - 1;

        var label = new System.Text.StringBuilder();
        int start = -1, end = 0;
        foreach (var part in method.ToDisplayParts(SymbolDisplayFormat.MinimallyQualifiedFormat))
        {
            if (index >= 0 && index < method.Parameters.Length &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[index], part.Symbol))
            {
                start = label.Length;
                end = start + part.ToString().Length;
            }
            label.Append(part.ToString());
        }
        return new(new SignatureHelp(label.ToString(), start < 0 ? null : new TextSpan(start, end - start)));
    }

    /// <inheritdoc/>
    public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken) =>
        GetTargetsAsync(snapshot, offset, SymbolQuery.All, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, SymbolQuery query,
        CancellationToken cancellationToken)
    {
        if ((uint)offset > snapshot.Length || Get(snapshot, cancellationToken) is not { } revision) return default;
        var (root, model) = revision;
        var at = root.FindToken(offset);
        if (!at.IsKind(SyntaxKind.IdentifierToken) && offset > 0) at = root.FindToken(offset - 1);
        if (!at.IsKind(SyntaxKind.IdentifierToken) || at.SpanStart > offset || at.Span.End < offset ||
            Symbol(model, at, cancellationToken) is not { } symbol) return default;

        var target = Canonical(symbol);
        var declaration = target.Locations.FirstOrDefault(l => l.SourceTree == model.SyntaxTree);
        var uses = ImmutableArray.CreateBuilder<TextSpan>();
        var external = ImmutableArray.CreateBuilder<DocumentLocation>();
        DocumentLocation? definition = null;
        if (query != SymbolQuery.Definition) Collect(root, model, null);
        foreach (var peer in peers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (declaration is null && definition is null &&
                target.Locations.FirstOrDefault(l => l.SourceTree == peer.Tree) is { } location)
                definition = new(peer.Uri, peer.Snapshot, Span(location.SourceSpan));
            if (query != SymbolQuery.Definition)
                Collect(peer.Tree.GetRoot(cancellationToken), model.Compilation.GetSemanticModel(peer.Tree), peer);
        }
        return new(new SymbolTargets(declaration is null ? null : Span(declaration.SourceSpan), uses.ToImmutable())
        {
            ExternalDefinition = definition, ExternalReferences = external.ToImmutable()
        });

        void Collect(SyntaxNode syntax, SemanticModel semantics, CSharpBuffer? peer)
        {
            foreach (var name in syntax.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (uses.Count + external.Count >= 4096) break;
                if (name.Identifier.ValueText != symbol.Name ||
                    semantics.GetSymbolInfo(name, cancellationToken).Symbol is not { } candidate ||
                    !SymbolEqualityComparer.Default.Equals(Canonical(candidate), target)) continue;
                var range = Span(name.Identifier.Span);
                if (peer is null) uses.Add(range);
                else external.Add(new(peer.Uri, peer.Snapshot, range));
            }
        }

        static ISymbol Canonical(ISymbol s) =>
            (s is IMethodSymbol { ReducedFrom: { } method } ? method : s).OriginalDefinition;
    }
}
