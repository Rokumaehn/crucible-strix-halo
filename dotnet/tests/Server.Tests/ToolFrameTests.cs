using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the strict-call frame scanner (server/tool_frame.py): whitespace/JSON skipping, value close detection,
// strict-tool recognition, and structural call-end discovery (including a raw value that itself holds an end tag).
public class ToolFrameTests
{
    private static Dictionary<string, object?> Dict(params (string K, object? V)[] pairs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    private static Dictionary<string, object?> Schema(string type) => Dict(("type", type));

    // A strict tool "f" with an integer property "a" and a raw-string property "s".
    private static IReadOnlyDictionary<string, object?> StrictDefs()
    {
        var props = Dict(("a", Schema("integer")), ("s", Schema("string")));
        var parameters = Dict(("type", "object"), ("properties", props));
        var f = Dict(("name", "f"), ("strict", true), ("parameters", parameters));
        return new Dictionary<string, object?> { ["f"] = f };
    }

    [Fact]
    public void Skip_And_JsonEnd_Basics()
    {
        Assert.Equal(5, ToolFrame.Skip("  \t\n\rabc", 0));
        Assert.Equal(0, ToolFrame.Skip("abc", 0));
        Assert.Equal(5, ToolFrame.JsonEnd("[1,2]", 0));
        Assert.Equal(9, ToolFrame.JsonEnd("{\"k\":\"}\"}", 0));   // a brace inside the string is ignored
        Assert.Equal(ToolFrame.Open, ToolFrame.JsonEnd("[1,", 0));
    }

    [Fact]
    public void ValueClose_Handles_Raw_Json_Scalar_Open_And_None()
    {
        Assert.Equal(3, ToolFrame.ValueClose("abc" + ToolFrame.ParameterClose, 0, true)!.Value);
        Assert.Equal(5, ToolFrame.ValueClose("[1,2]" + ToolFrame.ParameterClose, 0, false)!.Value);
        Assert.Equal(3, ToolFrame.ValueClose("123" + ToolFrame.ParameterClose, 0, false)!.Value);
        Assert.Equal(ToolFrame.Open, ToolFrame.ValueClose("[1,", 0, false)!.Value);
        Assert.Null(ToolFrame.ValueClose("xyz" + ToolFrame.End, 0, false));
    }

    [Fact]
    public void StrictParameters_Only_For_Strict_Advertised_Tools()
    {
        var strictFn = Dict(("name", "f"), ("strict", true), ("parameters", Dict(("type", "object"), ("properties", Dict()))));
        var plainFn = Dict(("name", "n"));
        var defs = new Dictionary<string, object?> { ["f"] = strictFn, ["n"] = plainFn };
        var b = new WorkBudget();
        Assert.NotNull(ToolFrame.StrictParameters("f", defs, b));
        Assert.Null(ToolFrame.StrictParameters("n", defs, b));
        Assert.Null(ToolFrame.StrictParameters("missing", defs, b));
    }

    [Fact]
    public void CallEnd_Reads_A_Strict_Call_With_A_Scalar_Value()
    {
        var call = ToolFrame.Start + "<function=f><parameter=a>1" + ToolFrame.ParameterClose + ToolFrame.FunctionClose + ToolFrame.End;
        Assert.Equal(call.Length - ToolFrame.End.Length, ToolFrame.CallEnd(call, 0, StrictDefs(), new WorkBudget()));
    }

    [Fact]
    public void CallEnd_Reads_A_Strict_Call_Whose_Raw_Value_Holds_An_End_Tag()
    {
        // The raw string value contains an end tag that must NOT close the call; only the parameter close does.
        var inner = "hello" + ToolFrame.End + "world";
        var call = ToolFrame.Start + "<function=f><parameter=s>" + inner + ToolFrame.ParameterClose + ToolFrame.FunctionClose + ToolFrame.End;
        Assert.Equal(call.Length - ToolFrame.End.Length, ToolFrame.CallEnd(call, 0, StrictDefs(), new WorkBudget()));
    }

    [Fact]
    public void StrictEnd_Matches_Its_Tags_At_The_Current_Position_Only()
    {
        // Prose after a value ends the call: the scanner matches a tag only where it reads (as Python's pattern.match
        // does), so the parameter tag further on is not reached.
        var call = ToolFrame.Start + "<function=f>" + ToolFrame.ParameterOpen + "s>a" + ToolFrame.ParameterClose
            + " junk more" + ToolFrame.ParameterOpen + "s>b" + ToolFrame.ParameterClose
            + ToolFrame.FunctionClose + ToolFrame.End;
        Assert.Null(ToolFrame.StrictEnd(call, ToolFrame.Start.Length, StrictDefs(), new WorkBudget()));
    }

    [Fact]
    public void CallEnd_Uses_First_End_Tag_For_A_Non_Strict_Tool()
    {
        var g = Dict(("name", "g"), ("parameters", Dict(("type", "object"), ("properties", Dict()))));
        var defs = new Dictionary<string, object?> { ["g"] = g };
        var call = ToolFrame.Start + "<function=g>some prose" + ToolFrame.End + "trailing";
        var expected = call.IndexOf(ToolFrame.End, ToolFrame.Start.Length, StringComparison.Ordinal);
        Assert.Equal(expected, ToolFrame.CallEnd(call, 0, defs, new WorkBudget()));
    }
}