using EditorKit.Core;
using EditorKit.Json;

namespace EditorKit.Playground;

internal static class PaletteSchema
{
    internal static readonly EditorLanguage Language = JsonLanguage.Create("""
        {
          "type": "object",
          "required": ["name", "version"],
          "additionalProperties": false,
          "properties": {
            "name": { "type": "string", "description": "Display name of this palette." },
            "version": { "type": "integer", "default": 2, "description": "Palette format version." },
            "preview": { "type": "boolean", "description": "Include the palette in the preview gallery." },
            "mode": {
              "type": "string", "enum": ["dark", "light", "system"],
              "description": "Color scheme used by the editor."
            },
            "accent": { "type": "string", "default": "#66E1BE", "description": "Accent color for active controls." },
            "author": { "type": "string", "description": "Palette designer or team." },
            "typography": {
              "type": "object", "description": "Font and spacing in the code view.",
              "additionalProperties": false,
              "properties": {
                "family": { "type": "string", "enum": ["Mono", "Menlo", "Consolas", "Cascadia Code"], "description": "Preferred font family." },
                "size": { "type": "integer", "default": 15, "description": "Font size in device-independent pixels." },
                "lineHeight": { "type": "number", "default": 1.6, "description": "Line spacing relative to the font size." },
                "ligatures": { "type": "boolean", "default": false, "description": "Combine compatible glyphs." },
                "weight": { "type": "string", "enum": ["normal", "medium", "bold"], "description": "Weight of body text." },
                "tabSize": { "type": "integer", "default": 2, "description": "Indent width in spaces." }
              }
            },
            "surface": {
              "type": "object", "description": "Backgrounds and dividers.", "additionalProperties": false,
              "properties": {
                "background": { "type": "string" }, "raised": { "type": "string" }, "edge": { "type": "string" }
              }
            },
            "text": {
              "type": "object", "description": "Text colors by emphasis.", "additionalProperties": false,
              "properties": {
                "normal": { "type": "string" }, "secondary": { "type": "string" }, "muted": { "type": "string" }
              }
            },
            "syntax": {
              "type": "object", "description": "Token colors for the code view.", "additionalProperties": false,
              "properties": {
                "function": { "type": "string" }, "keyword": { "type": "string" }, "string": { "type": "string" },
                "constant": { "type": "string" }, "type": { "type": "string" }, "comment": { "type": "string" }
              }
            },
            "tags": { "type": "array", "items": { "type": "string" }, "description": "Labels for the gallery." },
            "inherits": { "enum": [null, "base", "contrast"], "description": "Optional parent palette." }
          }
        }
        """);
}
