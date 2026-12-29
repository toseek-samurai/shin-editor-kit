using Acornima.Ast;

namespace EditorKit.JavaScript;

// Site is the original expression, not a generated wrapper. An open object
// may have more fields. Optional means the value may be absent, not null.
internal sealed record ReturnValue(Node Site, string Type)
{
    public Dictionary<string, ReturnValue>? Fields { get; init; }
    public List<ReturnValue>? Items { get; init; }
    public bool Optional { get; init; }
    public bool Open { get; init; }

    public static ReturnValue Choice(Node site, ReturnValue left, ReturnValue right)
    {
        if (left.Type == "array" && right.Type == "array")
        {
            if (left.Items is { Count: 0 }) return right;
            if (right.Items is { Count: 0 }) return left;
        }
        return new(site, "anyOf") { Items = [left, right], Optional = left.Optional || right.Optional };
    }

    public ReturnValue And(Node site, ReturnValue other)
    {
        if (Type is "unknown" or "null") return this;
        if (Type is "object" or "array") return other with { Optional = Optional || other.Optional };
        if (Type == other.Type && Type is "boolean" or "number" or "string")
            return new(site, Type) { Optional = Optional || other.Optional };
        return Choice(site, this, other);
    }

    public ReturnValue Fallback(Node site, ReturnValue other, bool includeFalsy)
    {
        if (Type == "unknown") return this;
        if (Type == "null") return other;
        if (Type == "anyOf" && Items != null)
        {
            var alternatives = Items.Where(v => v.Type != "null").ToList();
            if (alternatives is [{ Type: "array" } array] && other is { Type: "array", Items.Count: 0 })
                return array with { Optional = false };
            if (other.Type is not ("object" or "array") && alternatives.All(v => v.Type == other.Type))
                return other;
            alternatives.Add(other);
            return new(site, "anyOf") { Items = alternatives, Open = Open, Optional = other.Optional };
        }
        if (!Optional && (!includeFalsy || Type is "object" or "array")) return this;
        if (Type == "integer" && other.Type == "number") return new(site, "number");
        if (Type == other.Type && Type is not ("object" or "array")) return other;
        return Choice(site, this with { Optional = false }, other);
    }

    public ReturnValue Element(Node site)
    {
        if (Type != "array" || Items is not { Count: > 0 }) return new(site, "unknown");
        return Items.Count == 1 ? Items[0] : new(site, "anyOf") { Items = Items, Open = true };
    }

    // A property of a union is known only if all possible receivers describe it.
    public ReturnValue Read(Node site, string key, ref int budget, int depth = 0)
    {
        if (--budget < 0 || depth > 12) return new(site, "unknown");
        if (Type == "anyOf" && Items is { Count: > 0 })
        {
            var parts = new List<ReturnValue>(Items.Count);
            foreach (var item in Items)
            {
                var part = item.Read(site, key, ref budget, depth + 1);
                if (part.Type == "unknown") return part;
                parts.Add(part);
            }
            return new(site, "anyOf") { Items = parts, Optional = Optional || parts.Any(p => p.Optional), Open = Open };
        }
        if (Type is "array" or "string" && key == "length") return new(site, "number") { Optional = Optional };
        if (Fields == null || !Fields.TryGetValue(key, out var child)) return new(site, "unknown");
        return child with { Site = site, Optional = Optional || child.Optional };
    }
}
