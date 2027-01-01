using EditorKit.Core;
using EditorKit.Json;
using System.Collections.Immutable;

namespace EditorKit.Web;

public sealed class WebLanguages
{
    internal const int MaxLength = 262_144;
    internal static readonly LanguageAnalysis TooLarge = new()
    {
        Diagnostics = [new(default, "Web analysis size limit reached.", DiagnosticSeverity.Information)]
    };

    public EditorLanguage Css { get; } = CssLanguage.Create();
    internal EditorLanguage Declarations { get; } = CssLanguage.Create(inline: true);
    public EditorLanguage JavaScript { get; }
    public EditorLanguage Json { get; } = JsonLanguage.Create();
    public EditorLanguage Html { get; }
    internal ImmutableArray<string> ClassNames { get; }
    private readonly EditorLanguage? eventHandlers;
    private readonly ImmutableDictionary<string, (string Name, EditorLanguage Language)> scriptTypes;

    public WebLanguages(EditorLanguage javaScript, IEnumerable<string>? classes = null,
        EditorLanguage? eventHandlers = null,
        IReadOnlyDictionary<string, (string Name, EditorLanguage Language)>? scriptTypes = null)
    {
        JavaScript = javaScript;
        this.eventHandlers = eventHandlers;
        this.scriptTypes = scriptTypes?.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase) ??
            ImmutableDictionary<string, (string, EditorLanguage)>.Empty;
        ClassNames = classes == null ? [] : [.. classes.Where(WebSymbols.IsSimpleName)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        Html = CompositeLanguage.Create((snapshot, token) => Markup.Parse(this, snapshot, token),
            c => c is '<' or ' ' or '-' || char.IsAsciiLetter(c) ||
                JavaScript.Completion?.IsTrigger(c) == true || Json.Completion?.IsTrigger(c) == true ||
                eventHandlers?.Completion?.IsTrigger(c) == true ||
                this.scriptTypes.Values.Any(s => s.Language.Completion?.IsTrigger(c) == true));
    }

    internal (string Name, EditorLanguage? Language) Attribute(string name) => name switch
    {
        "style" => ("css", Declarations),
        "onclick" or "onchange" or "oninput" or "onsubmit" or "onkeydown" or "onkeyup" or
        "onfocus" or "onblur" or "onload" or "onerror" or "onpointerdown" or "onpointerup" =>
            ("javascript", eventHandlers),
        _ => ("", null)
    };

    internal static string EmbeddedName(string element, string type)
        => (element, type.Split(';', 2)[0].Trim().ToLowerInvariant()) switch
        {
            ("style", "" or "text/css") => "css",
            ("script", "application/json" or "application/ld+json" or "importmap") => "json",
            ("script", "" or "module" or "text/javascript" or "application/javascript") => "javascript",
            _ => ""
        };

    internal (string Name, EditorLanguage? Language) Embedded(string element, string type)
    {
        var name = EmbeddedName(element, type);
        if (name.Length == 0 && element == "script" &&
            scriptTypes.TryGetValue(type.Split(';', 2)[0].Trim(), out var custom)) return custom;
        return (name, name switch { "javascript" => JavaScript, "css" => Css, "json" => Json, _ => null });
    }
}
