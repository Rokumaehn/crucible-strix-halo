using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the tool argument schema engine (server/tool_schema.py): $ref resolution, declared types,
// structural validation, value matching, and JSON equality. Mirrors the pure-function assertions in
// server/tests/test_tool_schema_budget.py (the validate_request / ToolOutput / HTTP layers come later).
public class ToolSchemaTests
{
    private static Dictionary<string, object?> D(params (string K, object? V)[] pairs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    private static List<object?> L(params object?[] items) => new(items);

    private static WorkBudget B() => new();

    [Fact]
    public void Resolve_Follows_Local_Refs_And_Returns_Others_Unchanged()
    {
        var root = D(("$defs", D(("a", D(("type", "string"))))));
        var resolved = ToolSchema.Resolve(D(("$ref", "#/$defs/a")), root, B());
        Assert.Equal("string", ((Dictionary<string, object?>)resolved!)["type"]);
        var self = D(("type", "integer"));
        Assert.Same(self, ToolSchema.Resolve(self, root, B()));
    }

    [Fact]
    public void Resolve_Rejects_Non_Local_And_Missing_Refs()
    {
        Assert.Contains("only local", Assert.Throws<ValueError>(
            () => ToolSchema.Resolve(D(("$ref", "external.json")), D(), B())).Message);
        Assert.Contains("missing", Assert.Throws<ValueError>(
            () => ToolSchema.Resolve(D(("$ref", "#/$defs/nope")), D(), B())).Message);
    }

    [Fact]
    public void Resolve_Enforces_Reference_Chain_Limit()
    {
        var definitions = new Dictionary<string, object?>(StringComparer.Ordinal) { ["d0"] = D(("type", "integer")) };
        for (var i = 1; i <= 33; i++) definitions["d" + i] = D(("$ref", "#/$defs/d" + (i - 1)));
        var root = D(("$defs", definitions));
        var ex = Assert.Throws<ValueError>(() => ToolSchema.Types(D(("$ref", "#/$defs/d33")), root, B()));
        Assert.Contains("reference chain", ex.Message);
    }

    [Fact]
    public void Types_Reads_Declared_Lists_Branches_And_Properties()
    {
        AssertSet(L("string"), ToolSchema.Types(D(("type", "string")), D(), B()));
        AssertSet(L("string", "null"), ToolSchema.Types(D(("type", L("string", "null"))), D(), B()));
        AssertSet(L("object"), ToolSchema.Types(D(("properties", D())), D(), B()));
        AssertSet(L(), ToolSchema.Types(D(), D(), B())); // unconstrained
        AssertSet(L("string", "integer"), ToolSchema.Types(
            D(("anyOf", L(D(("type", "string")), D(("type", "integer"))))), D(), B()));
        // A branch without a type takes any type, so the whole anyOf is unconstrained.
        AssertSet(L(), ToolSchema.Types(D(("anyOf", L(D(), D(("type", "string"))))), D(), B()));
        // allOf is not consulted for type inference, so an allOf-only schema declares nothing.
        AssertSet(L(), ToolSchema.Types(D(("allOf", L(D(("type", "string"))))), D(), B()));
    }

    [Fact]
    public void Types_Rejects_Unsupported_Declarations()
    {
        Assert.Throws<ValueError>(() => ToolSchema.Types(D(("type", "wrong")), D(), B()));
        Assert.Throws<ValueError>(() => ToolSchema.Types(D(("type", 0L)), D(), B()));
    }

    [Fact]
    public void CheckSchema_Accepts_Valid_Schemas()
    {
        ToolSchema.CheckSchema(D(("type", "object"), ("properties", D(("a", D(("type", "integer")))))), D(), B());
        ToolSchema.CheckSchema(true, D(), B()); // boolean schemas are valid
        ToolSchema.CheckSchema(D(("type", "string"), ("minLength", 1L)), D(), B());
    }

    [Fact]
    public void CheckSchema_Rejects_Malformed_Schemas()
    {
        var b = B();
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("type", "wrong")), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("type", 0L)), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("anyOf", L())), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("allOf", "wrong")), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("required", L(0L))), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("maxItems", -1L)), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("properties", L())), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("$ref", "external.json")), D(), b));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(D(("$ref", "#/$defs/missing")), D(), b));
    }

    [Fact]
    public void CheckSchema_Validates_Unused_Definitions()
    {
        var root = D(("$defs", D(("unused", D(("type", "invalid"))))));
        Assert.Throws<ValueError>(() => ToolSchema.CheckSchema(root, root, B()));
    }

    [Fact]
    public void Matches_Checks_Types_Enum_Const_And_Bounds()
    {
        var b = B();
        Assert.True(ToolSchema.Matches(1L, D(("type", "integer")), D(), b));
        Assert.False(ToolSchema.Matches("x", D(("type", "integer")), D(), b));
        Assert.True(ToolSchema.Matches(1L, D(("type", "number")), D(), b));      // integer satisfies number
        Assert.False(ToolSchema.Matches(1.5d, D(("type", "integer")), D(), b));
        Assert.True(ToolSchema.Matches(true, D(("type", "boolean")), D(), b));
        Assert.False(ToolSchema.Matches(true, D(("type", "integer")), D(), b));  // boolean is not integer
        Assert.True(ToolSchema.Matches("ok", D(("enum", L(0L, "ok"))), D(), b));
        Assert.False(ToolSchema.Matches(1L, D(("enum", L(0L, "ok"))), D(), b));
        Assert.True(ToolSchema.Matches(1L, D(("const", 1L)), D(), b));
        Assert.False(ToolSchema.Matches(2L, D(("const", 1L)), D(), b));
        Assert.True(ToolSchema.Matches(5L, D(("type", "integer"), ("minimum", 0L)), D(), b));
        Assert.False(ToolSchema.Matches(-1L, D(("type", "integer"), ("minimum", 0L)), D(), b));
    }

    [Fact]
    public void Matches_Checks_Combinators()
    {
        var b = B();
        var anyIntOrStr = D(("anyOf", L(D(("type", "integer")), D(("type", "string")))));
        Assert.True(ToolSchema.Matches(1L, anyIntOrStr, D(), b));
        Assert.True(ToolSchema.Matches("x", anyIntOrStr, D(), b));
        Assert.False(ToolSchema.Matches(1.5d, anyIntOrStr, D(), b));
        var allIntNonNeg = D(("allOf", L(D(("type", "integer")), D(("minimum", 0L)))));
        Assert.True(ToolSchema.Matches(1L, allIntNonNeg, D(), b));
        Assert.False(ToolSchema.Matches(-1L, allIntNonNeg, D(), b));
        Assert.True(ToolSchema.Matches(1L, D(("oneOf", L(D(("type", "integer")), D(("type", "string"))))), D(), b));
        // oneOf requires exactly one branch to match; both of these do.
        Assert.False(ToolSchema.Matches(1L, D(("oneOf", L(D(("type", "integer")), D(("minimum", 0L))))), D(), b));
        Assert.True(ToolSchema.Matches("x", D(("not", D(("type", "integer")))), D(), b));
        Assert.False(ToolSchema.Matches(1L, D(("not", D(("type", "integer")))), D(), b));
    }

    [Fact]
    public void Matches_Boolean_Schemas_Accept_Or_Reject_Everything()
    {
        var b = B();
        Assert.True(ToolSchema.Matches("anything", true, D(), b));
        Assert.True(ToolSchema.Matches(1L, true, D(), b));
        Assert.False(ToolSchema.Matches("anything", false, D(), b));
    }

    [Fact]
    public void Matches_Checks_Object_Array_And_String_Structure()
    {
        var b = B();
        var obj = D(("type", "object"), ("required", L("a")), ("properties", D(("a", D(("type", "integer"))))));
        Assert.True(ToolSchema.Matches(D(("a", 1L)), obj, D(), b));
        Assert.False(ToolSchema.Matches(D(), obj, D(), b));            // missing required "a"
        Assert.False(ToolSchema.Matches(D(("a", "x")), obj, D(), b));  // "a" is not an integer
        var arr = D(("type", "array"), ("items", D(("type", "integer"))));
        Assert.True(ToolSchema.Matches(L(1L, 2L), arr, D(), b));
        Assert.False(ToolSchema.Matches(L(1L, "x"), arr, D(), b));
        Assert.True(ToolSchema.Matches("ab", D(("type", "string"), ("minLength", 2L)), D(), b));
        Assert.False(ToolSchema.Matches("a", D(("type", "string"), ("minLength", 2L)), D(), b));
    }

    [Fact]
    public void SameJson_Treats_Integer_As_Number_And_Is_Structural()
    {
        var b = B();
        Assert.True(ToolSchema.SameJson(5L, 5.0d, b));
        Assert.True(ToolSchema.SameJson(5L, 5L, b));
        Assert.False(ToolSchema.SameJson(5L, 6L, b));
        Assert.True(ToolSchema.SameJson("a", "a", b));
        Assert.False(ToolSchema.SameJson("a", "b", b));
        Assert.True(ToolSchema.SameJson(D(("a", 1L)), D(("a", 1L)), b));
        Assert.False(ToolSchema.SameJson(D(("a", 1L)), D(("a", 2L)), b));
        Assert.True(ToolSchema.SameJson(L(1L, 2L), L(1L, 2L), b));
        Assert.False(ToolSchema.SameJson(L(1L), L(1L, 2L), b));
        Assert.True(ToolSchema.SameJson(null, null, b));
        Assert.False(ToolSchema.SameJson(null, 1L, b));
    }

    [Fact]
    public void Reference_Dags_Are_Linear()
    {
        foreach (var keyword in new[] { "allOf", "anyOf", "oneOf" })
        {
            var root = ReferenceDag(keyword, 20);
            var value = (Dictionary<string, object?>)((Dictionary<string, object?>)root["properties"]!)["value"]!;
            var expected = keyword == "allOf" ? new HashSet<string>() : new HashSet<string> { "integer" };
            Assert.True(expected.SetEquals(ToolSchema.Types(value, root, B())));
            Assert.Equal(keyword != "oneOf", ToolSchema.Matches(1L, value, root, B()));
            Assert.False(ToolSchema.Matches("wrong", value, root, B()));
        }
    }

    // d0 is an integer; each dK wraps d(K-1) four times under the given combinator keyword.
    private static Dictionary<string, object?> ReferenceDag(string keyword, int depth)
    {
        var definitions = new Dictionary<string, object?>(StringComparer.Ordinal) { ["d0"] = D(("type", "integer")) };
        for (var level = 1; level <= depth; level++)
            definitions["d" + level] = D((keyword,
                Enumerable.Range(0, 4).Select(_ => (object?)D(("$ref", "#/$defs/d" + (level - 1)))).ToList()));
        return D(("type", "object"),
                 ("properties", D(("value", D(("$ref", "#/$defs/d" + depth))))),
                 ("$defs", definitions));
    }

    private static void AssertSet(List<object?> expected, HashSet<string> actual)
    {
        var expectedSet = expected.OfType<string>().ToHashSet(StringComparer.Ordinal);
        Assert.True(expectedSet.SetEquals(actual), $"expected {{{string.Join(",", expectedSet)}}} but got {{{string.Join(",", actual)}}}");
    }
}