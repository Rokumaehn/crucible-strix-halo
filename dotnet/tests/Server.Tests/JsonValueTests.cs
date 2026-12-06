using System.Text.Json;
using Server.Model;
using Xunit;

namespace Server.Tests;

// Smoke tests for the JSON-value foundation (server/json_values.py + the object? convention): parsing a
// request element, bounded strict validation, categories, and compact rendering. The schema engine and
// tool-call parser build on these.
public class JsonValueTests
{
    private static object? Parse(string json) => JsonFromElement.From(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void From_Maps_Every_Json_Kind_To_The_Convention()
    {
        Assert.Null(Parse("null"));
        Assert.Equal(true, Parse("true"));
        Assert.Equal(42L, Parse("42"));                 // integral -> long
        Assert.Equal(4.5d, Parse("4.5"));               // fractional -> double
        Assert.Equal("hi", Parse("\"hi\""));
        Assert.Equal(new List<object?> { 1L, "a" }, Parse("[1, \"a\"]"));
        var obj = Assert.IsType<Dictionary<string, object?>>(Parse("{\"k\": 1}"));
        Assert.Equal(1L, obj["k"]);
    }

    [Fact]
    public void From_Rejects_Duplicate_Fields()
    {
        Assert.Throws<ValueError>(() => Parse("{\"a\": 1, \"a\": 2}"));
    }

    [Fact]
    public void Validate_Enforces_Depth_And_Finiteness()
    {
        Assert.Equal(7L, JsonValue.Validate(7L, "f"));
        Assert.Equal("s", JsonValue.Validate("s", "f"));
        // JsonDocument caps its own nesting at 64, so build the over-deep value directly: 70 nested arrays.
        object? deep = null;
        for (var i = 0; i < 70; i++) deep = new List<object?> { deep };
        Assert.Throws<ApiError>(() => JsonValue.Validate(deep, "f")); // reaches depth 65 > 64
        Assert.Throws<ApiError>(() => JsonValue.Validate(double.NaN, "f"));
        Assert.Throws<ApiError>(() => JsonValue.Validate(int.MaxValue, "f")); // not a convention type (int, not long)
    }

    [Fact]
    public void Validate_Rejects_Lone_Surrogates()
    {
        var bad = "a\ud800b"; // lone high surrogate
        var error = Assert.Throws<ApiError>(() => JsonValue.Validate(bad, "messages"));
        Assert.Contains("valid Unicode", error.Message);
    }

    [Theory]
    [InlineData("null", "null")]
    [InlineData("true", "boolean")]
    [InlineData("3", "integer")]
    [InlineData("3.0", "integer")]   // an integral float is the integer category
    [InlineData("3.5", "number")]
    [InlineData("\"x\"", "string")]
    [InlineData("[]", "array")]
    [InlineData("{}", "object")]
    public void Category_Matches_Python(string json, string expected) =>
        Assert.Equal(expected, JsonValue.Category(Parse(json)));

    [Fact]
    public void Render_Is_Compact_And_Literal_NonAscii()
    {
        Assert.Equal("{\"a\":[1,2.5,\"x\\ny\"],\"b\":null}", JsonRender.ToText(Parse("{\"a\":[1,2.5,\"x\\ny\"],\"b\":null}")));
        Assert.Equal("\"café\"", JsonRender.ToText(Parse("\"café\""))); // ensure_ascii false keeps it literal
    }

    [Fact]
    public void Render_Refuses_NonFinite()
    {
        Assert.Throws<ValueError>(() => JsonRender.ToText(double.PositiveInfinity));
    }
}