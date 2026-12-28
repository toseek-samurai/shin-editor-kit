using EditorKit.Core;
using EditorKit.Json;

namespace EditorKit;

internal static class SettingsSample
{
    public static EditorDocument Create() => new("""
        {
          "name": "Moonrise",
          "mode": "dark",
          "preview": true,
          "theme": {
            "background": "#15171e",
            "accent": "#66e1be",
            "selection": "#304b69"
          },
          "editor": {
            "fontSize": 15,
            "lineHeight": 1.6,
            "tabSize": 2,
            "fontFamily": "Consolas"
          },
          "languages": [
            "JSON",
            "JavaScript",
            "PostgreSQL",
            "C#"
          ]
        }
        """);

    public static EditorLanguage Language() => JsonLanguage.Create("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "Theme name" },
            "mode": { "type": "string", "enum": ["dark", "light", "system"] },
            "preview": { "type": "boolean" },
            "theme": { "type": "object" },
            "editor": { "type": "object" },
            "languages": { "type": "array", "items": { "type": "string" } }
          }
        }
        """);
}
