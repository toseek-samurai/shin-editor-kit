using System.Text.Json;
using System.Text.Json.Nodes;
using Acornima.Ast;
using EditorKit.Core;

namespace EditorKit.JavaScript;

// Schema generation is opt-in. Live diagnostics walk the shapes directly, without
// serializing a schema for every editor revision.
internal sealed class ReturnSchema(CancellationToken token)
{
    private int budget = 2048;
    private InferenceGap gaps;

    public static JavaScriptOutput? Describe(List<ReturnValue> values, bool partial, CancellationToken token)
    {
        var writer = new ReturnSchema(token) { gaps = partial ? InferenceGap.ControlFlow : InferenceGap.None };
        var shape = writer.Variants(values, 0);
        if (writer.budget < 0) return null;
        var schema = JsonSerializer.SerializeToElement(shape);
        return new(schema, writer.gaps != InferenceGap.None) { Gaps = writer.gaps };
    }

    private JsonObject Unknown(InferenceGap reason)
    {
        gaps |= reason;
        return new();
    }

    private JsonObject Variants(List<ReturnValue>? values, int depth)
    {
        if (values == null || values.Count == 0)
            return Unknown(depth == 0 ? InferenceGap.ControlFlow : InferenceGap.EmptyArray);
        if (values.Count == 1) return Describe(values[0], depth);
        // An empty result on an early exit is valid for the element schema
        // learned from another branch. It cannot describe an element by itself.
        bool hasItems = values.Any(v => v is { Type: "array", Items.Count: > 0 });
        // Do not attach nodes until we know whether anyOf is necessary.
        var variants = new List<JsonObject>();
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (budget < 0) break;
            if (hasItems && value is { Type: "array", Items.Count: 0 }) continue;
            var item = Describe(value, depth + 1);
            if (distinct.Add(item.ToJsonString())) variants.Add(item);
            if (variants.Count > 16) return Unknown(InferenceGap.Limit);
        }
        return variants.Count == 1 ? variants[0] : new() { ["anyOf"] = new JsonArray([.. variants]) };
    }

    private JsonObject Describe(ReturnValue value, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0 || depth > 12) return Unknown(InferenceGap.Limit);
        if (value.Type == "unknown") return Unknown(value.Site switch
        {
            Identifier or MemberExpression or ChainExpression => InferenceGap.Member,
            CallExpression or AwaitExpression => InferenceGap.Call,
            _ => InferenceGap.Expression
        });
        if (value.Type == "anyOf") return Variants(value.Items, depth + 1);
        if (value.Open) gaps |= InferenceGap.DynamicObject;
        var schema = new JsonObject { ["type"] = value.Type };
        if (value.Type == "array") schema["items"] = Variants(value.Items, depth + 1);
        if (value.Fields != null)
        {
            var properties = new JsonObject();
            var required = new JsonArray();
            foreach (var (key, child) in value.Fields)
            {
                if (budget < 0) break;
                properties[key] = Describe(child, depth + 1);
                if (!child.Optional) required.Add(key);
            }
            schema["properties"] = properties;
            if (required.Count > 0) schema["required"] = required;
        }
        return schema;
    }

    public static void Check(List<ReturnValue> values, JsonElement schema, List<Diagnostic> issues, CancellationToken token)
    {
        var checker = new ReturnSchema(token);
        foreach (var value in values)
        {
            if (issues.Count >= 32 || checker.budget < 0) break;
            checker.Visit(value, schema, schema, "$", issues, 0);
        }
    }

    // Only report contradictions. Unknown expression types, unsupported schema
    // features and unresolved references are never interpreted as type errors.
    private void Visit(ReturnValue value, JsonElement rule, JsonElement root, string path,
        List<Diagnostic> issues, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0 || depth > 16 || issues.Count >= 32 || value.Type == "unknown") return;
        void Warn(string code, string message)
        {
            if (issues.Count >= 32) return;
            var site = value.Site;
            issues.Add(new(new(site.Start, Math.Min(48, site.End - site.Start)), message, DiagnosticSeverity.Warning)
                { Code = "js.return." + code });
        }

        if (rule.ValueKind == JsonValueKind.False) { Warn("forbidden", $"Return {path} is not allowed."); return; }
        if (rule.ValueKind != JsonValueKind.Object) return;
        if (rule.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind == JsonValueKind.String && reference.GetString() is { Length: <= 1024 } pointer &&
                pointer.StartsWith("#/", StringComparison.Ordinal))
            {
                var next = root;
                foreach (var key in pointer[2..].Split('/'))
                    if (next.ValueKind != JsonValueKind.Object || !next.TryGetProperty(
                        key.Replace("~1", "/").Replace("~0", "~"), out next)) return;
                Visit(value, next, root, path, issues, depth + 1);
            }
            return;
        }
        if (value.Type == "anyOf" && value.Items is { } choices)
        {
            int first = issues.Count;
            foreach (var choice in choices)
            {
                int before = issues.Count;
                Visit(choice, rule, root, path, issues, depth + 1);
                if (value.Open && issues.Count == before)
                {
                    issues.RemoveRange(first, issues.Count - first);
                    break;
                }
            }
            return;
        }
        if (rule.TryGetProperty("type", out var type) && !Accepts(type, value))
        {
            var expected = type.ValueKind == JsonValueKind.String ? type.GetString() : type.GetRawText();
            Warn("type", $"Return {path}: expected {expected}, got {value.Type}.");
            return;
        }
        if ((rule.TryGetProperty("anyOf", out var options) || rule.TryGetProperty("oneOf", out options)) &&
            options.ValueKind == JsonValueKind.Array)
        {
            var probe = new List<Diagnostic>();
            foreach (var variant in options.EnumerateArray())
            {
                probe.Clear();
                Visit(value, variant, root, path, probe, depth + 1);
                if (probe.Count == 0 || budget < 0) break;
            }
            if (budget >= 0 && probe.Count > 0) Warn("type", $"Return {path} matches no declared alternative.");
        }
        if (value.Type == "array" && value.Items != null && rule.TryGetProperty("items", out var item) &&
            !rule.TryGetProperty("prefixItems", out _))
        {
            foreach (var child in value.Items) Visit(child, item, root, path + "[]", issues, depth + 1);
        }
        if (value.Fields is not { } fields) return;
        if (!value.Open && rule.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var key in required.EnumerateArray())
            {
                if (issues.Count == 32 || --budget < 0) return;
                if (key.ValueKind == JsonValueKind.String && key.GetString() is { } name && !fields.ContainsKey(name))
                    Warn("missing", $"Return {path}: missing required property '{name}'.");
            }
        }
        rule.TryGetProperty("properties", out var props);
        rule.TryGetProperty("additionalProperties", out var extra);
        foreach (var (key, child) in fields)
        {
            if (issues.Count >= 32 || budget < 0) return;
            if (props.ValueKind == JsonValueKind.Object && props.TryGetProperty(key, out var field))
                Visit(child, field, root, path + "." + key, issues, depth + 1);
            else if (!rule.TryGetProperty("patternProperties", out _) && !child.Optional)
                Visit(child, extra, root, path + "." + key, issues, depth + 1);
        }
    }

    private static bool Accepts(JsonElement expected, ReturnValue actual)
    {
        if (expected.ValueKind == JsonValueKind.Array)
            return expected.EnumerateArray().Any(candidate => Accepts(candidate, actual));
        if (expected.ValueKind != JsonValueKind.String) return true;
        return expected.GetString() switch
        {
            "number" => actual.Type is "integer" or "number",
            "integer" => actual.Type == "integer" || actual.Type == "number" &&
                (actual.Site is not NumericLiteral literal || double.IsInteger(literal.Value)),
            "string" or "boolean" or "null" or "object" or "array" => actual.Type == expected.GetString(),
            _ => true
        };
    }
}
