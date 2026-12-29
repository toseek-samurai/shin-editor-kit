using EditorKit.Json;
using System.Text.Json;

namespace EditorKit.Tests;

public sealed class SchemaMergeTests
{
    [Fact]
    public void ExtendNestedOutputsWithoutChangingExistingRulesOrOptionalFields()
    {
        var output = JsonElement.Parse("""
            {"type":"object","additionalProperties":false,"required":["id"],"properties":{
                "id":{"type":"integer","minimum":1},
                "items":{"type":["array","null"],"maxItems":10,"items":{"type":"object","properties":{
                    "label":{"type":"string","description":"Display","maxLength":20}}}},
                "manual":{"type":"boolean"}}}
            """);
        var proposal = JsonElement.Parse("""
            {"type":"object","required":["id","items","sum"],"properties":{
                "id":{"type":"string"},
                "items":{"type":"array","items":{"type":"object","required":["label","value"],
                    "properties":{"label":{"type":"string"},"value":{"type":"integer"}}}},
                "sum":{"type":"number"}}}
            """);
        var merged = JsonLanguage.MergeInferredSchema(output, proposal);
        Assert.False(merged.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["id", "sum"], merged.GetProperty("required").EnumerateArray().Select(v => v.GetString()));
        var fields = merged.GetProperty("properties");
        var before = output.GetProperty("properties");
        Assert.False(before.TryGetProperty("sum", out _));
        Assert.True(JsonElement.DeepEquals(before.GetProperty("id"), fields.GetProperty("id")));
        Assert.True(fields.TryGetProperty("manual", out _));
        Assert.Equal(2, fields.GetProperty("items").GetProperty("type").GetArrayLength());
        Assert.Equal(10, fields.GetProperty("items").GetProperty("maxItems").GetInt32());
        var row = fields.GetProperty("items").GetProperty("items");
        Assert.Equal("value", Assert.Single(row.GetProperty("required").EnumerateArray()).GetString());
        Assert.Equal("Display", row.GetProperty("properties").GetProperty("label").GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(merged, JsonLanguage.MergeInferredSchema(merged, proposal)));
    }

    [Theory]
    [InlineData("""{"$ref":"#/$defs/a"}""")]
    [InlineData("""{"type":"string","pattern":"[A-Z]+"}""")]
    [InlineData("""{"type":["integer","object"]}""")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"object"}]}""")]
    [InlineData("""{"type":"object","properties":{"child":false}}""")]
    public void IncompatibleOrProtectedSchemasStayIntact(string source)
    {
        var current = JsonElement.Parse(source);
        var proposal = JsonElement.Parse("""{"type":"object","properties":{"child":{"type":"number"}}}""");
        Assert.True(JsonElement.DeepEquals(current, JsonLanguage.MergeInferredSchema(current, proposal)));
    }

    [Fact]
    public void EmptySchemaAcceptsAlternatives()
    {
        var choices = JsonElement.Parse("""{"anyOf":[{"type":"null"},{"type":"string"}]}""");
        Assert.True(JsonElement.DeepEquals(choices, JsonLanguage.MergeInferredSchema(JsonElement.Parse("{}"), choices)));
    }
}
