using Acornima;
using Acornima.Ast;
using EditorKit.Core;
using EditorKit.Workspace;
using HtmlAgilityPack;

namespace EditorKit.Web;

/// <summary>Explicitly group the documents that share selectors. No link following, I/O or script execution.</summary>
public static class WebSymbols
{
    public static bool IsSimpleName(string name) => name.Length > 0 && !char.IsAsciiDigit(name[0]) &&
        name.All(CssLanguage.Identifier);

    public static SymbolOccurrence[] Collect(string scope, string language, TextSnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.Length > WebLanguages.MaxLength) return [];
        string text = snapshot.GetText();
        var symbols = new List<SymbolOccurrence>();
        if (language == "html" && Markup.Read(text) is { } html)
        {
            foreach (var element in html.DocumentNode.Descendants())
            {
                token.ThrowIfCancellationRequested();
                if (element.NodeType != HtmlNodeType.Element) continue;
                foreach (var attr in element.Attributes)
                {
                    if (attr.Name is not ("id" or "class")) continue;
                    var value = new TextSpan(attr.ValueStartIndex, attr.ValueLength);
                    if (!value.Fits(text.Length)) continue;
                    int i = value.Start;
                    while (i < value.End)
                    {
                        if (char.IsWhiteSpace(text[i])) { i++; continue; }
                        int start = i++;
                        while (i < value.End && !char.IsWhiteSpace(text[i])) i++;
                        Add(attr.Name, start, i - start, attr.Name == "id");
                    }
                }
                if (element.Name is not ("style" or "script") || Markup.Body(element, text) is not { } body) continue;
                var kind = WebLanguages.EmbeddedName(element.Name, element.GetAttributeValue("type", ""));
                Scan(kind, body);
            }
        }
        else Scan(language, new(0, text.Length));
        return [.. symbols];

        void Add(string kind, int start, int length, bool declaration)
        {
            var name = text.Substring(start, length);
            if (IsSimpleName(name)) symbols.Add(new(new(scope, kind, name), new(start, length), declaration));
        }

        void Scan(string kind, TextSpan region)
        {
            if (kind == "css")
                CssLanguage.Scan(text.Substring(region.Start, region.Length), false, null,
                    (category, span) => Add(category, region.Start + span.Start, span.Length, category == "class"), token);
            if (kind != "javascript") return;
            var nodes = new Stack<Node>();
            try { nodes.Push(new Parser().ParseModule(text.Substring(region.Start, region.Length))); }
            catch (ParseErrorException) { return; }
            while (nodes.TryPop(out var node))
            {
                token.ThrowIfCancellationRequested();
                foreach (var child in node.ChildNodes) nodes.Push(child);
                if (node is not CallExpression { Callee: MemberExpression { Computed: false,
                        Object: Identifier { Name: "document" }, Property: Identifier method } } call ||
                    call.Arguments.Count != 1 || call.Arguments[0] is not StringLiteral literal) continue;
                int start = region.Start + literal.Start + 1, length = literal.End - literal.Start - 2;
                if (method.Name == "getElementById") Add("id", start, length, false);
                if (method.Name is "querySelector" or "querySelectorAll" && length > 1 && text[start] is '.' or '#')
                    Add(text[start] == '.' ? "class" : "id", start + 1, length - 1, false);
            }
        }
    }
}
