using System.Collections.Immutable;
using Acornima;
using Acornima.Ast;
using EditorKit.Core;
using Kind = EditorKit.Core.TokenKind;

namespace EditorKit.JavaScript;

/// <summary>JavaScript modules with tagged templates or host-defined function bodies. Parses text only.</summary>
public static class JavaScriptLanguage
{
    /// <summary>Parse an async function body with top-level return and await. Provides highlighting,
    /// syntax diagnostics, static host member completion and positional signature help. No runtime or I/O.</summary>
    public static EditorLanguage CreateFunctionBody(JavaScriptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var provider = new FunctionBodyLanguage(context);
        return new(provider, provider) { Signatures = provider };
    }

    /// <summary>Inject a provider into a bare tag such as sql. Expressions remain JavaScript;
    /// a question mark represents each interpolation in the embedded text.</summary>
    public static EditorLanguage Create(string tag, EditorLanguage language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        ArgumentNullException.ThrowIfNull(language);
        return CompositeLanguage.Create((source, token) => new Script(source, tag, language, token).Parse(),
            c => char.IsLetterOrDigit(c) || c is '_' or '$' || language.Completion?.IsTrigger(c) == true);
    }

    private sealed class Script(TextSnapshot snapshot, string tag, EditorLanguage language, CancellationToken cancellation)
    {
        private readonly List<SyntaxToken> tokens = [];
        private readonly List<Diagnostic> problems = [];
        private readonly List<LanguageRegion> regions = [];
        private readonly List<TextSpan> identifiers = [];
        private readonly List<TextSpan> expressions = [];

        public LanguageLayout Parse()
        {
            if (snapshot.Length > 262_144)
                return new(new() { Diagnostics = [new(default, "JavaScript analysis limit reached.", DiagnosticSeverity.Information)] }, []);
            string text = snapshot.GetText();
            var parser = new Parser(new ParserOptions { OnToken = Token, OnComment = Comment, Tolerant = false });
            Module program;
            try { program = parser.ParseModule(text); }
            catch (ParseErrorException error)
            {
                int at = Math.Clamp(error.Error.Index, 0, text.Length);
                problems.Add(new(new(at, at < text.Length ? 1 : 0), error.Description) { Code = "js.syntax" });
                if (at != text.Length || !text.Contains('`')) return Result(null);
                // Only recover an unfinished template if appending its closing
                // delimiter produces a real AST. Never include that suffix in an edit.
                tokens.Clear();
                identifiers.Clear();
                try { program = parser.ParseModule(text + "`"); }
                catch (ParseErrorException) { return Result(null); }
            }

            var names = new List<(string Name, string Kind, int End)>();
            foreach (var entry in program.Body)
                if (entry is VariableDeclaration declaration)
                    foreach (var variable in declaration.Declarations)
                        if (variable.Id is Identifier id) names.Add((id.Name, declaration.Kind.ToString().ToLowerInvariant(), variable.End));

            var nodes = new Stack<Node>();
            nodes.Push(program);
            while (nodes.TryPop(out var node))
            {
                cancellation.ThrowIfCancellationRequested();
                // Publish actual binding names. A template tag after '=' is not a declaration.
                var binding = node switch
                {
                    VariableDeclarator { Id: Identifier id } => id,
                    FunctionDeclaration { Id: Identifier id } => id,
                    ClassDeclaration { Id: Identifier id } => id,
                    _ => null
                };
                if (binding != null && binding.End <= snapshot.Length)
                    tokens.Add(new(new(binding.Start, binding.End - binding.Start), Kind.Variable));
                if (node is TaggedTemplateExpression { Tag: Identifier name } tagged && name.Name == tag)
                {
                    if (regions.Count >= 64)
                    {
                        problems.Add(new(new(name.Start, name.End - name.Start), "Template count limit reached.",
                            DiagnosticSeverity.Information)
                        { Code = "js.limit" });
                        break;
                    }
                    AddTemplate(text, tagged, name);
                }
                foreach (var child in node.ChildNodes) nodes.Push(child);
            }
            return Result(new Locals(identifiers, expressions, names));
        }

        private LanguageLayout Result(ICompletionProvider? completion) => new(new()
        {
            Tokens = [.. tokens.OrderBy(t => t.Span.Start)],
            Diagnostics = [.. problems]
        }, [.. regions.OrderBy(r => r.Projection.Region.Start)], completion);

        private void AddTemplate(string source, TaggedTemplateExpression tagged, Identifier name)
        {
            var marker = new TextSpan(name.Start, name.End - name.Start);
            tokens.Add(new(marker, Kind.Function, $"Embedded {tag}"));
            var map = TemplateProjection.Create(snapshot, source, tagged.Quasi);
            if (map is null)
            {
                problems.Add(new(marker, "Cannot map template escapes unambiguously.", DiagnosticSeverity.Warning)
                { Code = "js.template" });
                return;
            }
            regions.Add(new(tag, map, language)
            {
                Encode = TemplateProjection.Encode,
                Allows = edits => TemplateProjection.PreservesHoles(map.Host, source, edits)
            });
            ref readonly var parts = ref tagged.Quasi.Quasis;
            for (int i = 1; i < parts.Count; i++)
            {
                int start = parts[i - 1].End, end = parts[i].Start;
                tokens.Add(new(new(start, 2), Kind.Keyword, "JavaScript expression"));
                tokens.Add(new(new(end - 1, 1), Kind.Keyword));
                expressions.Add(new(start + 2, end - start - 3));
            }
        }

        private void Token(in Token token)
        {
            cancellation.ThrowIfCancellationRequested();
            if (token.End > snapshot.Length || token.Start >= token.End) return;
            var span = new TextSpan(token.Start, token.End - token.Start);
            switch (token.Kind)
            {
                case Acornima.TokenKind.Keyword or Acornima.TokenKind.NullLiteral or Acornima.TokenKind.BooleanLiteral:
                    tokens.Add(new(span, Kind.Keyword)); break;
                case Acornima.TokenKind.NumericLiteral or Acornima.TokenKind.BigIntLiteral:
                    tokens.Add(new(span, Kind.Number)); break;
                case Acornima.TokenKind.StringLiteral or Acornima.TokenKind.RegExpLiteral:
                    tokens.Add(new(span, Kind.String)); break;
                case Acornima.TokenKind.Identifier: identifiers.Add(span); break;
            }
        }

        private void Comment(in Comment comment)
        {
            if (comment.End <= snapshot.Length)
                tokens.Add(new(new(comment.Start, comment.End - comment.Start), Kind.Comment));
        }
    }

    // An intentionally local completion source, not a JavaScript scope resolver.
    private sealed class Locals(List<TextSpan> identifiers, List<TextSpan> expressions,
        List<(string Name, string Kind, int End)> names) : ICompletionProvider
    {
        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int at = request.Offset;
            if (!expressions.Any(s => s.Start <= at && at <= s.End)) return new(ImmutableArray<CompletionItem>.Empty);
            var word = identifiers.FirstOrDefault(s => s.Start <= at && at <= s.End);
            if (word.Length == 0) return new(ImmutableArray<CompletionItem>.Empty);
            var source = request.Snapshot;
            string prefix = source.GetText(source.GetPoint(word.Start), source.GetPoint(at));
            var items = ImmutableArray.CreateBuilder<CompletionItem>();
            foreach (var (name, kind, end) in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (end < word.Start && name.StartsWith(prefix, StringComparison.Ordinal))
                    items.Add(new(name, word, name, kind, "JavaScript module binding"));
            }
            return new(items.ToImmutable());
        }
    }
}
