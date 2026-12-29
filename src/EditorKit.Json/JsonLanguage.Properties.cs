using System.Text;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Json;

public sealed partial class JsonLanguage
{
    /// <summary>Return null if the local provider cannot use this schema. Never resolve remote references.</summary>
    public static EditorLanguage? TryCreate(string schema)
    {
        try { return Create(schema); }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException
            or InvalidOperationException or FormatException or OverflowException) { return null; }
    }

    /// <summary>Select an existing top-level value or insert a missing property in one undoable edit.
    /// Returns UTF-16 points in the resulting revision, or null for malformed, duplicate, non-object,
    /// oversized or unwritable input. Call on the document owner's thread.</summary>
    public static (TextPoint Start, TextPoint End)? SelectOrInsertProperty(EditorDocument document, string name,
        JsonElement initialValue, int indent = 2)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(name);
        if (indent is < 0 or > 32) throw new ArgumentOutOfRangeException(nameof(indent));
        var snapshot = document.Snapshot;
        if (snapshot.Length > JsonTokens.MaxLength || name.Length > JsonTokens.MaxLength) return null;
        string text = snapshot.GetText();
        bool empty;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty(name, out _)) return Locate(snapshot, bytes, name);
            empty = !root.EnumerateObject().Any();
        }
        catch (JsonException) { return null; }

        if (document.IsReadOnly || initialValue.ValueKind == JsonValueKind.Undefined) return null;
        int closing = text.AsSpan().TrimEnd().Length - 1;
        int insert = text.AsSpan(0, closing).TrimEnd().Length;
        string prefix = (empty ? "" : ",") + document.NewLine + new string(' ', indent) +
                        JsonSerializer.Serialize(name) + ": ";
        string value = JsonSerializer.Serialize(initialValue);
        string replacement = prefix + value + document.NewLine;
        if (replacement.Length > JsonTokens.MaxLength - snapshot.Length + closing - insert) return null;
        var edit = new TextEdit(snapshot.GetPoint(insert), snapshot.GetPoint(closing), replacement);
        if (document.ApplyEdits(snapshot, edit) is not { } change) return null;
        int start = insert + prefix.Length;
        return (change.After.GetPoint(start), change.After.GetPoint(start + value.Length));
    }

    private static (TextPoint, TextPoint)? Locate(TextSnapshot snapshot, ReadOnlySpan<byte> bytes, string name)
    {
        var reader = new Utf8JsonReader(bytes);
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName ||
                !reader.ValueTextEquals(name)) continue;
            reader.Read();
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            int first = Encoding.UTF8.GetCharCount(bytes[..start]);
            int length = Encoding.UTF8.GetCharCount(bytes[start..(int)reader.BytesConsumed]);
            return (snapshot.GetPoint(first), snapshot.GetPoint(first + length));
        }
        return null;
    }
}
