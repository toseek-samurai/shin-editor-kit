using System.Text.Json;
using System.Text.Json.Nodes;

namespace EditorKit.Json;

public sealed partial class JsonLanguage
{
    /// <summary>Extend a JSON Schema with inferred structure. Existing types, annotations,
    /// constraints and requiredness take precedence. References and compositions are opaque.
    /// This is for reviewing proposals, not for validating values or fetching references.</summary>
    public static JsonElement MergeInferredSchema(JsonElement current, JsonElement inferred)
    {
        if (current.ValueKind != JsonValueKind.Object || inferred.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected JSON Schema objects.");
        var result = JsonObject.Create(current)!;
        MergeStructure(result, inferred, 0);
        return JsonSerializer.SerializeToElement(result);
    }

    private static void MergeStructure(JsonObject target, JsonElement proposal, int depth)
    {
        if (depth >= 32 || proposal.ValueKind != JsonValueKind.Object || target.Any(property =>
            property.Key is "$ref" or "$dynamicRef" or "allOf" or "anyOf" or "oneOf" or "not"
                or "if" or "then" or "else" or "prefixItems" or "const" or "enum")) return;

        if (!proposal.TryGetProperty("type", out var suggested))
        {
            if (proposal.TryGetProperty("anyOf", out var alternatives) && alternatives.ValueKind == JsonValueKind.Array &&
                !target.ContainsKey("type") && !target.ContainsKey("properties") && !target.ContainsKey("items"))
                target["anyOf"] = JsonArray.Create(alternatives);
            return;
        }
        if (suggested.ValueKind != JsonValueKind.String || suggested.GetString() is not { } type ||
            type is not ("object" or "array" or "string" or "integer" or "number" or "boolean" or "null")) return;
        if (target.TryGetPropertyValue("type", out var declared))
        {
            if (declared is JsonArray union)
            {
                var kinds = union.Where(n => n?.ToString() != "null").ToArray();
                if (kinds.Length != 1 || kinds[0]?.ToString() != type) return;
            }
            else if (declared?.ToString() != type) return;
        }
        else
        {
            if (target.ContainsKey("properties") && type != "object" || target.ContainsKey("items") && type != "array") return;
            target["type"] = type;
        }

        if (type == "array" && proposal.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            if (!target.TryGetPropertyValue("items", out var element)) target["items"] = JsonObject.Create(items);
            else if (element is JsonObject existing) MergeStructure(existing, items, depth + 1);
        }
        if (type != "object" || !proposal.TryGetProperty("properties", out var fields) || fields.ValueKind != JsonValueKind.Object)
            return;

        var properties = target["properties"] as JsonObject ?? new JsonObject();
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateObject())
        {
            if (properties.TryGetPropertyValue(field.Name, out var child))
            {
                if (child is JsonObject existing) MergeStructure(existing, field.Value, depth + 1);
            }
            else if (field.Value.ValueKind == JsonValueKind.Object)
            {
                added.Add(field.Name);
                properties.Add(field.Name, JsonObject.Create(field.Value));
            }
        }
        if (added.Count == 0) return;
        target["properties"] ??= properties;
        if (!proposal.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array) return;
        var names = target["required"] as JsonArray ?? new JsonArray();
        foreach (var entry in required.EnumerateArray())
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } key &&
                added.Contains(key) && !names.Any(n => n?.ToString() == key)) names.Add(key);
        if (names.Count > 0) target["required"] ??= names;
    }
}
