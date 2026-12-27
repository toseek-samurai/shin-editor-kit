using Avalonia.Media;
using EditorKit.Avalonia;

namespace EditorKit.Playground;

// A deliberately small, line-local colorizer for the fixtures, not a language service.
internal sealed class SampleColors(bool light)
{
    private readonly IBrush keyword = Brush.Parse(light ? "#813FB7" : "#CDA7FF");
    private readonly IBrush literal = Brush.Parse(light ? "#9C4B00" : "#F5BE82");
    private readonly IBrush call = Brush.Parse(light ? "#006B5E" : "#68DCC2");
    private readonly IBrush identifier = Brush.Parse(light ? "#1F589C" : "#8BC8FF");
    private readonly IBrush constant = Brush.Parse(light ? "#AD3351" : "#FFA096");
    private readonly IBrush comment = Brush.Parse(light ? "#60767B" : "#81979C");

    public IEnumerable<Highlight> HighlightLine(string text)
    {
        for (int i = 0; i < text.Length;)
        {
            var start = i;
            char c = text[i++];
            if (c == '/' && i < text.Length && text[i] == '/')
            {
                yield return new(start, text.Length - start, comment);
                yield break;
            }
            if (c is '"' or '\'')
            {
                while (i < text.Length)
                {
                    char next = text[i++];
                    if (next == c) break;
                    if (next == '\\' && i < text.Length) i++;
                }
                yield return new(start, i - start, i < text.Length && text[i] == ':' ? identifier : literal);
            }
            else if (char.IsDigit(c))
            {
                while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
                yield return new(start, i - start, constant);
            }
            else if (char.IsLetter(c) || c == '_')
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                var brush = text[start..i] switch
                {
                    "export" or "interface" or "const" or "type" or "function" or "return" or "for" or "let" => keyword,
                    "true" or "false" or "null" or "TAU" => constant,
                    "string" or "number" => identifier,
                    _ when i < text.Length && text[i] == '(' => call,
                    _ when char.IsUpper(c) || i < text.Length && text[i] == ':' => identifier,
                    _ => null
                };
                if (brush is not null) yield return new(start, i - start, brush);
            }
        }
    }
}
