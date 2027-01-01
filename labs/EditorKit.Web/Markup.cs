using System.Collections.Immutable;
using System.Net;
using System.Text;
using EditorKit.Core;
using HtmlAgilityPack;

namespace EditorKit.Web;

internal sealed class Markup(ImmutableArray<string> classes, List<TextSpan> classValues) : ICompletionProvider
{
    private static readonly string[] Tags = ["a", "article", "body", "button", "div", "footer", "form", "h1",
        "head", "header", "html", "label", "li", "main", "nav", "p", "script", "section", "span", "style", "title", "ul"];
    private static readonly string[] Attributes = ["aria-label", "class", "href", "id", "name", "src", "style", "title", "type"];

    internal static HtmlDocument? Read(string text)
    {
        var document = new HtmlDocument { OptionMaxNestedChildNodes = 128, OptionReadEncoding = false };
        try { document.LoadHtml(text); }
        // HtmlAgilityPack reports excessive nesting as a plain Exception.
        catch (Exception error) when (error.GetType() == typeof(Exception)) { return null; }
        return document;
    }

    internal static LanguageLayout Parse(WebLanguages languages, TextSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Length > WebLanguages.MaxLength) return new(WebLanguages.TooLarge, []);
        var text = snapshot.GetText();
        var document = Read(text);
        if (document == null) return new(new() { Diagnostics = [new(default, "HTML nesting limit reached.")] }, []);
        List<SyntaxToken> tokens = [];
        List<LanguageRegion> regions = [];
        List<Diagnostic> issues = [];
        List<FoldRange> folds = [];
        List<TextSpan> classValues = [];
        foreach (var element in document.DocumentNode.Descendants())
        {
            token.ThrowIfCancellationRequested();
            if (element.NodeType == HtmlNodeType.Comment)
            {
                Color(element.StreamPosition, element.OriginalOuterLength, TokenKind.Comment);
                continue;
            }
            if (element.NodeType != HtmlNodeType.Element) continue;
            Color(element.StreamPosition + 1, element.Name.Length, TokenKind.Keyword);
            var close = element.EndNode?.StreamPosition ?? -1;
            if (close > element.StreamPosition && close < text.Length && text.AsSpan(close).StartsWith("</"))
            {
                Color(close + 2, element.Name.Length, TokenKind.Keyword);
                int first = snapshot.GetPoint(element.StreamPosition).Line, last = snapshot.GetPoint(close).Line;
                if (last > first + 1) folds.Add(new(first, last));
            }
            foreach (var attr in element.Attributes)
            {
                Color(attr.StreamPosition, attr.Name.Length, TokenKind.Property);
                var range = new TextSpan(attr.ValueStartIndex, attr.ValueLength);
                if (range.Start <= 0 || !range.Fits(text.Length)) continue;
                char quote = text[range.Start - 1];
                if (attr.Name == "class" && quote is '"' or '\'') classValues.Add(range);
                var embedded = languages.Attribute(attr.Name);
                if (embedded.Language != null && quote is '\'' or '"' && regions.Count < 128)
                {
                    var map = AttributeProjection(snapshot, range, text);
                    regions.Add(new(embedded.Name, map, embedded.Language)
                    {
                        Encode = s => s.Replace("&", "&amp;").Replace(quote.ToString(), quote == '"' ? "&quot;" : "&#39;")
                    });
                }
                else Color(range.Start, range.Length, TokenKind.String);
            }
            if (element.Name is not ("script" or "style")) continue;
            var (name, child) = languages.Embedded(element.Name, element.GetAttributeValue("type", ""));
            if (child == null) continue;
            var body = Body(element, text);
            if (body == null) continue;
            if (regions.Count >= 128)
            {
                issues.Add(new(body.Value, "Too many embedded regions.", DiagnosticSeverity.Information));
                break;
            }
            var region = body.Value;
            var terminator = "</" + element.Name;
            if (region.End == text.Length)
                issues.Add(new(new(element.StreamPosition + 1, element.Name.Length), "Missing " + terminator + ">."));
            regions.Add(new(name, new(snapshot, region), child)
            {
                Allows = edits => KeepsBoundary(snapshot, text, region, terminator, edits)
            });
        }
        return new(new() { Tokens = [.. tokens.OrderBy(t => t.Span.Start)], Diagnostics = [.. issues],
            Folds = [.. folds] }, [.. regions], new Markup(languages.ClassNames, classValues));

        void Color(int start, int length, TokenKind kind)
        {
            var span = new TextSpan(start, length);
            if (length > 0 && span.Fits(text.Length)) tokens.Add(new(span, kind));
        }
    }

    internal static TextSpan? Body(HtmlNode node, string source)
    {
        int start = node.InnerStartIndex;
        if (start <= node.StreamPosition || start > source.Length || source[start - 1] != '>')
        {
            // Unclosed raw-text elements may have no inner span yet. Only complete
            // opening tags start an injection; quoted '>' characters are not delimiters.
            char quoted = default;
            start = -1;
            for (int i = node.StreamPosition + 1 + node.Name.Length; i < source.Length; i++)
            {
                char c = source[i];
                if (quoted != default)
                {
                    if (c == quoted) quoted = default;
                }
                else if (c is '"' or '\'') quoted = c;
                else if (c == '<') return null;
                else if (c == '>') { start = i + 1; break; }
            }
            if (start < 0) return null;
        }
        if (start > 1 && source[start - 2] == '/') return null;
        int end = node.EndNode?.StreamPosition ?? -1;
        if (end < start || end > source.Length) end = source.Length;
        return new(start, end - start);
    }

    // Refuse delimiter injection even if the new closing tag is split across edits.
    private static bool KeepsBoundary(TextSnapshot snapshot, string text, TextSpan region, string delimiter,
        ImmutableArray<TextEdit> edits)
    {
        var builder = new StringBuilder(text, region.Start, region.Length, region.Length);
        int limit = region.End;
        foreach (var edit in edits.OrderByDescending(e => e.Start))
        {
            int start = snapshot.GetOffset(edit.Start), end = snapshot.GetOffset(edit.End);
            if (start < region.Start || end < start || end > limit) return false;
            builder.Remove(start - region.Start, end - start).Insert(start - region.Start, edit.Text);
            limit = start;
        }
        return !builder.ToString().Contains(delimiter, StringComparison.OrdinalIgnoreCase);
    }

    private static TextProjection AttributeProjection(TextSnapshot host, TextSpan range, string text)
    {
        var changes = new List<ProjectionChange>();
        for (int i = range.Start; i < range.End; i++)
        {
            if (text[i] != '&') continue;
            int end = text.IndexOf(';', i, Math.Min(32, range.End - i));
            if (end < 0) continue;
            var raw = text[i..(end + 1)];
            var decoded = WebUtility.HtmlDecode(raw);
            if (decoded == raw) continue;
            changes.Add(new(new(i, raw.Length), decoded));
            i = end;
        }
        return new(host, range, [.. changes]);
    }

    public bool IsTrigger(char typed) => typed is '<' or ' ' || char.IsAsciiLetter(typed);

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int at = request.Offset;
        if (request.Snapshot.Length > WebLanguages.MaxLength || (uint)at > request.Snapshot.Length)
            return new(ImmutableArray<CompletionItem>.Empty);
        string text = request.Snapshot.GetText();
        foreach (var value in classValues)
        {
            if (at < value.Start || at > value.End) continue;
            int from = at, to = at;
            while (from > value.Start && !char.IsWhiteSpace(text[from - 1])) from--;
            while (to < value.End && !char.IsWhiteSpace(text[to])) to++;
            var filter = text[from..at];
            return new(classes.Where(name => name.StartsWith(filter, StringComparison.Ordinal)).Take(100)
                .Select(name => new CompletionItem(name, new(from, to - from), name, "CSS class")).ToImmutableArray());
        }
        int opening = text.AsSpan(0, at).LastIndexOfAny('<', '>');
        if (opening < 0 || text[opening] != '<') return new(ImmutableArray<CompletionItem>.Empty);
        int start = at;
        while (start > opening && CssLanguage.Identifier(text[start - 1])) start--;
        bool closing = text[opening..start] == "</";
        bool tag = start == opening + 1 || closing;
        int end = at;
        while (end < text.Length && CssLanguage.Identifier(text[end])) end++;
        var prefix = text[start..at];
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        foreach (var name in tag ? Tags : Attributes)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var pair = tag && !closing && (end == text.Length || text[end] == '<');
            var insertion = pair ? $"{name}></{name}>" : name;
            items.Add(new(name, new(start, end - start), insertion, tag ? "HTML element" : "HTML attribute",
                Placeholder: pair ? new TextSpan(name.Length + 1, 0) : null));
        }
        return new(items.ToImmutable());
    }
}
