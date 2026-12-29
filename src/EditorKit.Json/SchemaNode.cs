using System.Text.Json;

namespace EditorKit.Json;

// Deliberately small, local vocabulary. Reject unsupported constraints at setup;
// never resolve a schema, URI or reference from the document being edited.
internal sealed class SchemaNode
{
    public string? Type { get; }
    public string? Description { get; }
    public Dictionary<string, SchemaNode> Properties { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Required { get; } = new(StringComparer.Ordinal);
    public bool Closed { get; }
    public SchemaNode? Items { get; }
    private readonly JsonElement[] choices = [];
    private readonly string? choiceError;
    public static readonly string[] Untyped = ["{}", "[]", "\"\"", "true", "false", "null"];
    public string[] Literals { get; }
    public (string Name, string Quoted, SchemaNode Field)[] Fields { get; }
    public string Hint { get; }

    private readonly int? minLength, maxLength, minItems, maxItems;
    public bool HasSmallChoiceSet => choices.Length is > 0 and <= 6 && Literals.All(text => text.Length <= 128);

    public static SchemaNode Parse(JsonElement root)
    {
        var definitions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var resolved = new Dictionary<string, SchemaNode>(StringComparer.Ordinal);
        var resolving = new HashSet<string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected a schema object.");
        foreach (var section in root.EnumerateObject())
        {
            if (section.Name is not ("$defs" or "definitions")) continue;
            foreach (var entry in section.Value.EnumerateObject())
            {
                var key = entry.Name.Replace("~", "~0").Replace("/", "~1");
                definitions.Add($"#/{section.Name}/{key}", entry.Value);
            }
        }
        foreach (var name in definitions.Keys) Resolve(name);
        return Read(root, isRoot: true);

        SchemaNode Resolve(string name)
        {
            if (resolved.TryGetValue(name, out var result)) return result;
            if (!definitions.TryGetValue(name, out var definition))
                throw new NotSupportedException("Only declared local #/$defs or #/definitions entries are supported.");
            if (resolving.Count >= 32 || !resolving.Add(name))
                throw new NotSupportedException("Recursive or excessively deep schema reference.");
            result = Read(definition, isRoot: false);
            resolving.Remove(name);
            return resolved[name] = result;
        }

        SchemaNode Read(JsonElement node, bool isRoot)
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("$ref", out var reference))
                return new(node, child => Read(child, isRoot: false), isRoot);
            if (node.EnumerateObject().Any(p => p.Name != "$ref" &&
                !(isRoot && p.Name is "$defs" or "definitions" or "$schema" or "$id" or "title")))
                throw new NotSupportedException("Constraints beside $ref are not supported.");
            return Resolve(reference.GetString() ?? throw new ArgumentException("Invalid schema reference."));
        }
    }

    private static int CountLimit(JsonElement value) =>
        value.TryGetInt32(out var count) && count >= 0 ? count : throw new ArgumentException("Expected a nonnegative limit.");

    private SchemaNode(JsonElement definition, Func<JsonElement, SchemaNode> read, bool isRoot)
    {
        if (definition.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected a schema object.");
        JsonElement? seed = null;
        foreach (var keyword in definition.EnumerateObject())
        {
            var value = keyword.Value;
            switch (keyword.Name)
            {
                case "title": case "$schema": case "$id": break;
                case "$defs" or "definitions" when isRoot: break;
                case "minLength": minLength = CountLimit(value); break;
                case "maxLength": maxLength = CountLimit(value); break;
                case "minItems": minItems = CountLimit(value); break;
                case "maxItems": maxItems = CountLimit(value); break;
                case "type":
                    Type = value.GetString();
                    if (Type is not ("object" or "array" or "string" or "integer" or "number" or "boolean" or "null"))
                        throw new ArgumentException("Expected a single JSON type.");
                    break;
                case "description": Description = value.GetString(); break;
                case "properties":
                    foreach (var property in value.EnumerateObject())
                        Properties.Add(property.Name, read(property.Value));
                    break;
                case "items": Items = read(value); break;
                case "additionalProperties": Closed = !value.GetBoolean(); break;
                case "required":
                    foreach (var key in value.EnumerateArray())
                        Required.Add(key.GetString() ?? throw new ArgumentException("Expected a required name."));
                    break;
                case "const":
                    if (choices.Length != 0) throw new NotSupportedException("Choose either enum or const.");
                    choices = [value];
                    break;
                case "enum":
                    if (choices.Length != 0) throw new NotSupportedException("Choose either enum or const.");
                    choices = value.EnumerateArray().ToArray();
                    if (choices.Length == 0) throw new ArgumentException("Expected at least one enum value.");
                    break;
                case "default": seed = value; break;
                default: throw new NotSupportedException($"Unsupported local schema keyword: {keyword.Name}.");
            }
        }
        if (minLength > maxLength || minItems > maxItems) throw new ArgumentException("Inverted schema limits.");
        Fields = Properties.OrderByDescending(p => Required.Contains(p.Key))
            .Select(p => (p.Key, JsonSerializer.Serialize(p.Key), p.Value)).ToArray();
        Literals = choices.Length > 0 ? choices.Select(v => v.GetRawText()).ToArray() : Type switch
        {
            "object" => ["{}"],
            "array" => ["[]"],
            "boolean" => ["true", "false"],
            "integer" or "number" => ["0"],
            "string" => ["\"\""],
            "null" => ["null"],
            _ when Items is not null => ["[]"],
            _ => Untyped
        };
        var detail = choices.Length > 0 ? string.Join(" | ", Literals) : Type;
        Hint = string.Join("\n", new[] { detail, Description }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (choices.Length > 0)
        {
            choiceError = $"Expected one of: {string.Join(", ", Literals)}.";
            if (choices.Any(choice => !MatchesType(choice) || SizeError(choice) is not null)) throw new ArgumentException("Enum conflicts with schema type.");
        }
        if (seed is { } literal)
        {
            if (Validate(literal) is not null) throw new ArgumentException("Default conflicts with schema type or enum.");
            string raw = literal.GetRawText();
            Literals = [raw, .. Literals.Where(v => v != raw)];
        }
    }

    public string? Validate(JsonElement value)
    {
        if (!MatchesType(value)) return $"Expected {Type}.";
        if (SizeError(value) is { } error) return error;
        foreach (var choice in choices)
            if (JsonElement.DeepEquals(choice, value)) return null;
        return choiceError;
    }

    private string? SizeError(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && (minLength.HasValue || maxLength.HasValue))
        {
            int count = value.GetString()!.EnumerateRunes().Count();
            if (count < minLength) return $"Expected at least {minLength} characters.";
            if (count > maxLength) return $"Expected at most {maxLength} characters.";
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() < minItems) return $"Expected at least {minItems} items.";
            if (value.GetArrayLength() > maxItems) return $"Expected at most {maxItems} items.";
        }
        return null;
    }

    public string? CanonicalChoice(JsonElement value)
    {
        if (choices.Length == 0 || value.ValueKind != JsonValueKind.String) return null;
        var input = value.GetString();
        string? result = null;
        foreach (var choice in choices)
        {
            if (choice.ValueKind != JsonValueKind.String ||
                !string.Equals(choice.GetString(), input, StringComparison.OrdinalIgnoreCase)) continue;
            if (result is not null) return null;
            result = choice.GetRawText();
        }
        return result;
    }

    private bool MatchesType(JsonElement value) =>
        Type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && (value.TryGetInt64(out _) || IsInteger(value.GetRawText())),
            _ => true
        };

    // A valid JSON number may have a fraction and exponent. Do not round it through double.
    private static bool IsInteger(ReadOnlySpan<char> number)
    {
        int exponent = 0;
        int e = number.IndexOfAny('e', 'E');
        if (e >= 0)
        {
            if (!int.TryParse(number[(e + 1)..], System.Globalization.CultureInfo.InvariantCulture, out exponent))
                exponent = number[e + 1] == '-' ? int.MinValue : int.MaxValue;
            number = number[..e];
        }
        number = number.TrimStart('-');
        int dot = number.IndexOf('.');
        int fractionalDigits = dot < 0 ? 0 : number.Length - dot - 1;
        long discard = (long)fractionalDigits - exponent;
        for (int i = number.Length - 1; discard > 0 && i >= 0; i--)
        {
            if (number[i] == '.') continue;
            if (number[i] != '0') return false;
            discard--;
        }
        return true;
    }
}
