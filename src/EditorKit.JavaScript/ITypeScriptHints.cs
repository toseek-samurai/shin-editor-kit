using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.JavaScript;

internal interface ITypeScriptHints
{
    Task<JsonElement> HintsAsync(TextSnapshot snapshot, CancellationToken token);
    Task<JsonElement> SymbolsAsync(TextSnapshot snapshot, CancellationToken token);
    Task<JsonElement> DocumentationAsync(TextSnapshot snapshot, int offset, CancellationToken token);
}
