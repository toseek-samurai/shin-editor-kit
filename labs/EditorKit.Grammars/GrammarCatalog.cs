using System.Collections.Immutable;
using System.Diagnostics;
using EditorKit.Core;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;

namespace EditorKit.Grammars;

/// <summary>Optional lexical coverage only. Create one per host; bind explicitly instead of replacing semantic providers.</summary>
public sealed class GrammarCatalog
{
    private readonly Lazy<RegistryOptions> options = new(() => new RegistryOptions(ThemeName.DarkPlus));
    private readonly object gate = new();
    private readonly HashSet<string> warmed = new(StringComparer.Ordinal);
    private static readonly TimeSpan LineBudget = TimeSpan.FromMilliseconds(150);
    private Registry? registry;

    public EditorLanguage ForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension) || !extension.StartsWith('.'))
            throw new ArgumentException("Expected a file extension.", nameof(extension));
        return new(new Syntax(this, extension.ToLowerInvariant()));
    }

    private sealed class Syntax(GrammarCatalog catalog, string extension) : ILanguageAnalyzer
    {
        private readonly LanguageRevisionCache<LanguageAnalysis> previous =
            new((snapshot, token) => catalog.Tokenize(extension, snapshot, token));

        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(previous.Get(snapshot, cancellationToken));
        }
    }

    private static LanguageAnalysis Unavailable(string message) => new()
    {
        HasDiagnosticReport = false,
        Diagnostics = [new(default, message, DiagnosticSeverity.Information) { Code = "grammar.unavailable" }]
    };

    private LanguageAnalysis Tokenize(string extension, TextSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Length > 262_144 || snapshot.LongestLine > 16_384 || snapshot.LineCount > 10_000)
            return Unavailable("Document exceeds grammar limits.");
        // Registry creation and tokenization happen on the analyzer worker, never during selection.
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var scope = options.Value.GetScopeByExtension(extension);
            if (string.IsNullOrEmpty(scope)) return Unavailable("No grammar for this extension.");
            registry ??= new Registry(options.Value);
            var grammar = registry.LoadGrammar(scope);
            if (grammar == null) return Unavailable("Grammar unavailable.");
            if (!warmed.Contains(scope))
            {
                // TextMate lazily compiles the root rules on first use. Do not
                // charge that setup to the first document or keep its line state.
                token.ThrowIfCancellationRequested();
                grammar.TokenizeLine(string.Empty, null, LineBudget);
                // Python creates a second set of expression rules only inside a parameter list.
                if (extension == ".py") grammar.TokenizeLine("def f(x):", null, LineBudget);
                warmed.Add(scope);
            }
            var tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
            IStateStack? state = null;
            var watch = Stopwatch.StartNew();
            for (int line = 0; line < snapshot.LineCount; line++)
            {
                token.ThrowIfCancellationRequested();
                var text = snapshot.GetLine(line);
                var started = watch.Elapsed;
                var result = grammar.TokenizeLine(text, state, LineBudget);
                if (watch.Elapsed - started >= LineBudget || watch.ElapsedMilliseconds > 750)
                    return Unavailable("Grammar analysis time limit reached.");
                state = result.RuleStack;
                var offset = snapshot.GetOffset(new(line, 0));
                foreach (var item in result.Tokens)
                {
                    int end = Math.Min(item.EndIndex, text.Length);
                    if (item.StartIndex < 0 || end <= item.StartIndex) continue;
                    if (Classify(item.Scopes) is { } kind)
                        tokens.Add(new(new(offset + item.StartIndex, end - item.StartIndex), kind));
                }
            }
            return new() { Tokens = tokens.ToImmutable(), HasDiagnosticReport = false };
        }
    }

    private static TokenKind? Classify(IEnumerable<string> scopes)
    {
        TokenKind? kind = null;
        foreach (var scope in scopes)
        {
            if (scope.StartsWith("comment", StringComparison.Ordinal)) return TokenKind.Comment;
            if (scope.StartsWith("string", StringComparison.Ordinal)) kind = TokenKind.String;
            else if (scope.StartsWith("constant.numeric", StringComparison.Ordinal)) kind = TokenKind.Number;
            else if (scope.StartsWith("keyword", StringComparison.Ordinal) || scope.StartsWith("storage", StringComparison.Ordinal) ||
                     scope.StartsWith("constant.language", StringComparison.Ordinal)) kind = TokenKind.Keyword;
            else if (scope.StartsWith("entity.name.function", StringComparison.Ordinal) ||
                     scope.StartsWith("support.function", StringComparison.Ordinal)) kind = TokenKind.Function;
            else if (scope.StartsWith("entity.name", StringComparison.Ordinal)) kind = TokenKind.Type;
            else if (scope.StartsWith("variable", StringComparison.Ordinal)) kind = TokenKind.Variable;
            else if (scope.StartsWith("support.type.property-name", StringComparison.Ordinal)) kind = TokenKind.Property;
        }
        return kind;
    }
}
