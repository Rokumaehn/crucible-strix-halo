using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the free functions of the tool-call parser (server/tool_output.py): the call-start search, the held
// suffix, whole-number rewriting, one parameter's value, and one whole call in either tag form. Tag text is built
// from the scanners' constants so no literal tag appears in this source.
public class ToolCallsTests
{
    private static Dictionary<string, object?> Dict(params (string K, object? V)[] pairs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    private static Dictionary<string, object?> Schema(string type) => Dict(("type", type));

    // A tool "read" with a string "path", an integer "offset" and an object "flags".
    private static IReadOnlyDictionary<string, object?> Defs()
    {
        var props = Dict(("path", Schema("string")), ("offset", Schema("integer")),
            ("flags", Dict(("type", "object"), ("properties", Dict()))));
        var read = Dict(("name", "read"), ("parameters", Dict(("type", "object"), ("properties", props))));
        return new Dictionary<string, object?> { ["read"] = read };
    }

    // A strict tool "f": a raw-string property "s" and an object property "o" that requires a string "t".
    private static IReadOnlyDictionary<string, object?> StrictDefs()
    {
        var props = Dict(("s", Schema("string")),
            ("o", Dict(("type", "object"), ("properties", Dict(("t", Schema("string")))), ("required", new List<object?> { "t" }))));
        var f = Dict(("name", "f"), ("strict", true), ("parameters", Dict(("type", "object"), ("properties", props))));
        return new Dictionary<string, object?> { ["f"] = f };
    }

    private static string Fn(string name) => "<" + "function=" + name + ">";

    private static string Param(string key, string value) =>
        ToolFrame.ParameterOpen + key + ">" + value + ToolFrame.ParameterClose;

    private static string Call(string name, params string[] parameters) =>
        Fn(name) + "\n" + string.Join("\n", parameters) + "\n" + ToolFrame.FunctionClose;

    private static string Name(Dictionary<string, object?> call) =>
        (string)((Dictionary<string, object?>)call["function"]!)["name"]!;

    private static string Arguments(Dictionary<string, object?> call) =>
        (string)((Dictionary<string, object?>)call["function"]!)["arguments"]!;

    private static void AssertMalformed(Action action, string code)
    {
        var error = Assert.Throws<ApiError>(action);
        Assert.Equal(502, error.Status);
        Assert.Equal(code, error.Code);
        Assert.StartsWith("Malformed model tool call: ", error.Message);
    }

    [Fact]
    public void FirstStart_Finds_The_Earliest_Call_Start()
    {
        Assert.Equal(3, ToolCalls.FirstStart("abc" + ToolFrame.Start));
        Assert.Equal(0, ToolCalls.FirstStart(ToolInvoke.Start + "abc"));
        Assert.Equal(3, ToolCalls.FirstStart("aaa" + ToolInvoke.Start + "bbb" + ToolFrame.Start));
        Assert.Equal(-1, ToolCalls.FirstStart("nothing here"));
        Assert.Equal(4, ToolCalls.FirstStart("xxxx" + ToolFrame.Start, 4));
        Assert.Equal(-1, ToolCalls.FirstStart("xxxx" + ToolFrame.Start, 5));
    }

    [Fact]
    public void Held_Is_The_Longest_Suffix_That_Can_Grow_Into_A_Start_Tag()
    {
        Assert.Equal(0, ToolCalls.Held(""));
        Assert.Equal(0, ToolCalls.Held("abc"));
        Assert.Equal(4, ToolCalls.Held("x<inv"));
        Assert.Equal(9, ToolCalls.Held("abc<tool_cal"));
        Assert.Equal(ToolFrame.Start.Length - 1, ToolCalls.Held(new string('q', 40) + ToolFrame.Start[..10]));
    }

    [Fact]
    public void WholeNumbers_Rewrites_Integral_Floats_Upto_2_Pow_53()
    {
        Assert.Equal(1L, ToolCalls.WholeNumbers(1.0));
        Assert.Equal(0L, ToolCalls.WholeNumbers(-0.0));
        Assert.Equal(1.5, ToolCalls.WholeNumbers(1.5));
        Assert.Equal(1e20, ToolCalls.WholeNumbers(1e20));   // above the limit: a JavaScript integer loses digits
        Assert.Equal(double.PositiveInfinity, ToolCalls.WholeNumbers(double.PositiveInfinity));
        Assert.Equal(7L, ToolCalls.WholeNumbers(7L));
        Assert.Equal("s", ToolCalls.WholeNumbers("s"));
        Assert.Null(ToolCalls.WholeNumbers(null));
        var nested = Dict(("a", new List<object?> { 1.0, Dict(("b", 2.0)) }));
        Assert.Equal(JsonRender.ToText(Dict(("a", new List<object?> { 1L, Dict(("b", 2L)) }))),
            JsonRender.ToText(ToolCalls.WholeNumbers(nested)));
    }

    [Fact]
    public void ArgumentValue_Keeps_A_Declared_String_As_Its_Raw_Text()
    {
        var budget = new WorkBudget();
        Assert.Equal("a.py", ToolCalls.ArgumentValue("\na.py\n", Schema("string"), Schema("string"), budget));
        Assert.Equal("", ToolCalls.ArgumentValue("\n\n", Schema("string"), Schema("string"), budget));
    }

    [Fact]
    public void ArgumentValue_Parses_JSON_For_A_Non_String_Type()
    {
        var budget = new WorkBudget();
        var root = Schema("integer");
        Assert.Equal(4L, ToolCalls.ArgumentValue("\n4\n", root, root, budget));
        Assert.Equal("{\"a\":[1,true,null]}",
            JsonRender.ToText(ToolCalls.ArgumentValue("\n{\"a\":[1,true,null]}\n", Schema("object"), Schema("object"), budget)));
    }

    [Fact]
    public void ArgumentValue_Records_And_Keeps_The_Raw_Text_When_JSON_Fails()
    {
        var budget = new WorkBudget();
        var root = Schema("integer");
        var soft = new List<string>();
        Assert.Equal("{x}", ToolCalls.ArgumentValue("\n{x}\n", root, root, budget, soft));
        Assert.Equal(new List<string> { "parameter_json" }, soft);
        AssertMalformed(() => ToolCalls.ArgumentValue("\n{x}\n", root, root, budget), "parameter_json");
    }

    [Fact]
    public void ArgumentValue_Keeps_The_Raw_Text_For_A_Non_Finite_Number()
    {
        var budget = new WorkBudget();
        var root = Schema("number");
        var soft = new List<string>();
        Assert.Equal("1e999", ToolCalls.ArgumentValue("\n1e999\n", root, root, budget, soft));
        Assert.Equal(new List<string> { "parameter_json" }, soft);
    }

    [Fact]
    public void ArgumentValue_Records_A_Schema_Mismatch_And_Keeps_The_Parsed_Value()
    {
        var budget = new WorkBudget();
        var root = Dict(("type", "array"), ("items", Schema("string")));
        var soft = new List<string>();
        var value = ToolCalls.ArgumentValue("\n[1]\n", root, root, budget, soft);
        Assert.Equal("[1]", JsonRender.ToText(value));
        Assert.Equal(new List<string> { "schema_mismatch" }, soft);
    }

    [Fact]
    public void ArgumentValue_Whole_Off_Keeps_An_Integral_Float()
    {
        var budget = new WorkBudget();
        var root = Schema("number");
        Assert.Equal(1.0, ToolCalls.ArgumentValue("\n1.0\n", root, root, budget));
        Assert.Equal(1L, ToolCalls.ArgumentValue("\n1.0\n", root, root, budget, null, true));
    }

    [Fact]
    public void ParseFunction_Reads_Every_Parameter_Type_In_Block_Order()
    {
        var call = ToolCalls.ParseFunction(Call("read", Param("path", "\na.py\n"), Param("offset", "\n4\n"),
            Param("flags", "\n{}\n")), Defs(), new WorkBudget());
        Assert.Equal("read", Name(call));
        Assert.Equal("{\"path\":\"a.py\",\"offset\":4,\"flags\":{}}", Arguments(call));
        Assert.StartsWith("call_", (string)call["id"]!);
        Assert.Equal("function", call["type"]);
    }

    [Fact]
    public void ParseFunction_Keeps_The_Parameter_Order_Of_The_Block()
    {
        var first = ToolCalls.ParseFunction(Call("read", Param("offset", "\n1\n"), Param("path", "\np\n")), Defs(), new WorkBudget());
        var second = ToolCalls.ParseFunction(Call("read", Param("path", "\np\n"), Param("offset", "\n1\n")), Defs(), new WorkBudget());
        Assert.Equal("{\"offset\":1,\"path\":\"p\"}", Arguments(first));
        Assert.Equal("{\"path\":\"p\",\"offset\":1}", Arguments(second));
    }

    [Fact]
    public void ParseFunction_Rejects_A_Call_Off_Its_Form()
    {
        AssertMalformed(() => ToolCalls.ParseFunction("no function tag here", Defs(), new WorkBudget()), "function_tag");
        // A block that reaches its end without closing the function holds neither a parameter tag nor the end.
        AssertMalformed(() => ToolCalls.ParseFunction(Fn("read") + "\n" + Param("path", "\na\n"), Defs(), new WorkBudget()),
            "parameter_tag");
        AssertMalformed(() => ToolCalls.ParseFunction(Call("read", Param("path", "\na\n"), Param("path", "\nb\n")),
            Defs(), new WorkBudget()), "duplicate_parameter");
        AssertMalformed(() => ToolCalls.ParseFunction(Call("read", Param("path", "\na\n")) + " done", Defs(), new WorkBudget()),
            "unexpected_text");
    }

    [Fact]
    public void ParseFunction_Rejects_A_Missing_Parameter_End_Tag()
    {
        var block = Fn("read") + "\n" + ToolFrame.ParameterOpen + "path>a\n" + ToolFrame.FunctionClose;
        AssertMalformed(() => ToolCalls.ParseFunction(block, Defs(), new WorkBudget()), "incomplete_call");
    }

    [Fact]
    public void ParseFunction_Passes_An_Advertised_Name_Shaped_Unknown_Function_Through()
    {
        var soft = new List<string>();
        var call = ToolCalls.ParseFunction(Call("rm_rf", Param("p", "\nx\n")), Defs(), new WorkBudget(), soft);
        Assert.Equal("rm_rf", Name(call));
        Assert.Equal("{\"p\":\"x\"}", Arguments(call));
        Assert.Equal(new List<string> { "unknown_function" }, soft);
        // A name the next request could not send back in its history is not passed through.
        AssertMalformed(() => ToolCalls.ParseFunction(Call("rm rf", Param("p", "\nx\n")), Defs(), new WorkBudget(), soft),
            "unknown_function");
    }

    [Fact]
    public void ParseFunction_Checks_A_Strict_Tool_Strictly_Even_With_A_Soft_List()
    {
        var soft = new List<string>();
        var block = Call("f", Param("o", "\n{\"t\":1}\n"));
        AssertMalformed(() => ToolCalls.ParseFunction(block, StrictDefs(), new WorkBudget(), soft), "schema_mismatch");
        Assert.Empty(soft);
    }

    [Fact]
    public void ParseFunction_Lets_A_Schema_Only_Failure_Pass_For_A_Non_Strict_Tool()
    {
        // The advertised object requires a "limit" the block never sends: the parameters are fine, the object is not.
        var loose = Dict(("name", "read"), ("parameters", Dict(("type", "object"),
            ("properties", Dict(("offset", Schema("integer")))), ("required", new List<object?> { "limit" }))));
        var defs = new Dictionary<string, object?> { ["read"] = loose };
        var soft = new List<string>();
        var call = ToolCalls.ParseFunction(Call("read", Param("offset", "\n4\n")), defs, new WorkBudget(), soft);
        Assert.Equal("{\"offset\":4}", Arguments(call));
        Assert.Equal(new List<string> { "schema_mismatch" }, soft);
    }

    [Fact]
    public void ParseFunction_Reads_The_Invoke_Form()
    {
        var block = ToolInvoke.Start + " name=\"read\">\n"
            + "<" + "parameter name=\"path\">a.py" + ToolFrame.ParameterClose + "\n"
            + "<" + "parameter name=\"offset\">4" + ToolFrame.ParameterClose + "\n"
            + ToolInvoke.End;
        var call = ToolCalls.ParseFunction(block, Defs(), new WorkBudget(), null, ToolInvoke.InvokeForm);
        Assert.Equal("read", Name(call));
        Assert.Equal("{\"path\":\"a.py\",\"offset\":4}", Arguments(call));
    }

    [Fact]
    public void ParseFunction_Reads_A_Strict_Value_That_Holds_The_Parameter_Close_Tag()
    {
        var inner = "{\"t\":\"x" + ToolFrame.ParameterClose + "y\"}";
        var block = Call("f", Param("o", "\n" + inner + "\n"));
        var call = ToolCalls.ParseFunction(block, StrictDefs(), new WorkBudget());
        Assert.Equal("{\"o\":{\"t\":\"x" + ToolFrame.ParameterClose + "y\"}}", Arguments(call));
    }
}