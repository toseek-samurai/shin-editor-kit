using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.Workspace;

namespace EditorKit.Web;

/// <summary>Small CSS lexer for editor feedback. It does not validate the cascade or apply styles.</summary>
public sealed class CssLanguage : ILanguageAnalyzer, ICompletionProvider
{
    private static readonly string[] Properties = ["background", "background-color", "border", "border-radius",
        "color", "display", "flex", "flex-direction", "font-family", "font-size", "font-weight", "gap",
        "grid-template-columns", "height", "margin", "opacity", "padding", "position", "width", "z-index"];
    private readonly bool inline;
    private CssLanguage(bool inline) => this.inline = inline;

    public static EditorLanguage Create(bool inline = false)
    {
        var provider = new CssLanguage(inline);
        return new(provider, provider);
    }

    public bool IsTrigger(char typed) => char.IsAsciiLetter(typed) || typed == '-';

    internal static bool Identifier(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int at = request.Offset;
        if ((uint)at > request.Snapshot.Length || request.Snapshot.Length > WebLanguages.MaxLength)
            return new(ImmutableArray<CompletionItem>.Empty);
        var text = request.Snapshot.GetText();
        int start = at;
        while (start > 0 && Identifier(text[start - 1])) start--;
        int before = start;
        while (before > 0 && char.IsWhiteSpace(text[before - 1])) before--;
        if (before == 0 ? !inline : text[before - 1] is not ('{' or ';')) return new(ImmutableArray<CompletionItem>.Empty);
        int end = at;
        while (end < text.Length && Identifier(text[end])) end++;
        string prefix = text[start..at];
        bool colon = text.AsSpan(end).TrimStart().StartsWith(":");
        return new(Properties.Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p => new CompletionItem(p, new(start, end - start), colon ? p : p + ": ", "CSS property")).ToImmutableArray());
    }

    public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Length > WebLanguages.MaxLength) return new(WebLanguages.TooLarge);
        var tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
        Scan(snapshot.GetText(), inline, tokens, null, cancellationToken);
        return new(new LanguageAnalysis { Tokens = tokens.ToImmutable() });
    }

    internal static void Scan(string text, bool inline, ImmutableArray<SyntaxToken>.Builder? tokens,
        Action<string, TextSpan>? selector, CancellationToken token)
    {
        int depth = inline ? 1 : 0;
        for (int i = 0; i < text.Length;)
        {
            token.ThrowIfCancellationRequested();
            int start = i;
            char c = text[i++];
            TokenKind kind;
            if (c == '/' && i < text.Length && text[i] == '*')
            {
                var close = text.IndexOf("*/", i + 1, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 2;
                kind = TokenKind.Comment;
            }
            else if (c is '\'' or '"')
            {
                while (i < text.Length)
                {
                    char ch = text[i++];
                    if (ch == c) break;
                    if (ch == '\\' && i < text.Length) i++;
                }
                kind = TokenKind.String;
            }
            else if (Identifier(c))
            {
                while (i < text.Length && Identifier(text[i])) i++;
                if (depth == 0 && start > 0 && text[start - 1] is '.' or '#' && !char.IsAsciiDigit(c))
                    selector?.Invoke(text[start - 1] == '.' ? "class" : "id", new(start, i - start));
                kind = depth == 0 ? TokenKind.Type : char.IsAsciiDigit(c) ? TokenKind.Number :
                    text.AsSpan(i).TrimStart().StartsWith(":") ? TokenKind.Property : TokenKind.Variable;
            }
            else
            {
                if (c == '{') depth++;
                if (c == '}' && depth > 0) depth--;
                continue;
            }
            tokens?.Add(new(new(start, i - start), kind));
        }
    }
}
