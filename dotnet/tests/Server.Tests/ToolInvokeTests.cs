using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the invoke-form block scanner (server/tool_invoke.py): a complete block, the start tag while it grows,
// prose that names the tag, a block that leaves the form after a parameter tag, the final flag, and a strict tool's
// value close. Tag text is assembled from the scanners' constants so no literal tag appears in this source.
public class ToolInvokeTests
{
    private static Dictionary<string, object?> Dict(params (string K, object? V)[] pairs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    private static Dictionary<string, object?> Schema(string type) => Dict(("type", type));

    // A plain tool "read" and a strict tool "f" with a raw-string property "s" and an object property "o".
    private static IReadOnlyDictionary<string, object?> Defs()
    {
        var read = Dict(("name", "read"), ("parameters", Dict(("type", "object"), ("properties", Dict()))));
        var props = Dict(("s", Schema("string")),
            ("o", Dict(("type", "object"), ("properties", Dict(("t", Schema("string")))))));
        var f = Dict(("name", "f"), ("strict", true), ("parameters", Dict(("type", "object"), ("properties", props))));
        return new Dictionary<string, object?> { ["read"] = read, ["f"] = f };
    }

    private static string Open(string name) => ToolInvoke.Start + " name=\"" + name + "\">";

    private static string Param(string name, string value) =>
        "<" + "parameter name=\"" + name + "\">" + value + ToolFrame.ParameterClose;

    [Fact]
    public void BlockEnd_Finds_The_End_Tag_Of_A_Complete_Block()
    {
        var text = Open("read") + "\n" + Param("path", "a.py") + "\n" + ToolInvoke.End;
        var end = ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget());
        Assert.NotNull(end);
        Assert.Equal(text.Length - ToolInvoke.End.Length, end!.Value);
    }

    [Fact]
    public void BlockEnd_Is_Open_While_The_Start_Tag_Grows()
    {
        var texts = new[] { "<", "<i", "<invo", ToolInvoke.Start, ToolInvoke.Start + " na",
                            ToolInvoke.Start + " name=\"re", ToolInvoke.Start + " name=\"" };
        foreach (var text in texts)
            Assert.Equal(ToolFrame.Open, ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget())!.Value);
    }

    [Fact]
    public void BlockEnd_Is_Open_Inside_A_Block_Before_Its_First_Parameter()
    {
        foreach (var text in new[] { Open("read"), Open("read") + "\n", Open("read") + "\n<" + "par",
                                     Open("read") + "\n" + Param("path", "a") + "<" + "para" })
            Assert.Equal(ToolFrame.Open, ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget())!.Value);
    }

    [Fact]
    public void BlockEnd_Is_Null_For_Prose_That_Names_The_Tag()
    {
        // Text that leaves the form before its first parameter tag is prose, even when a parameter tag follows it.
        var texts = new[] { "Use " + ToolInvoke.Start + ">.", "Claude writes " + Open("read") + " blocks. Done.",
                            Open("read") + "\nhello\n" + Param("path", "a.py") + "\n" + ToolInvoke.End };
        foreach (var text in texts)
            Assert.Null(ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget()));
    }

    [Fact]
    public void BlockEnd_Is_Broken_When_Text_Leaves_The_Form_After_A_Parameter()
    {
        var texts = new[] { Open("read") + "\n" + Param("path", "a") + " x\n" + ToolInvoke.End,
                            Open("read") + "\n" + Param("path", "a") + "\n" + ToolInvoke.End[..^1] + "d" };
        foreach (var text in texts)
            Assert.Equal(ToolInvoke.Broken, ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget())!.Value);
    }

    [Fact]
    public void BlockEnd_Final_Makes_An_Open_Block_Prose_Or_Broken()
    {
        // The output has ended: a block still open is prose before its first parameter tag and a malformed call after.
        Assert.Null(ToolInvoke.BlockEnd(Open("read") + "\n<" + "par", 0, Defs(), new WorkBudget(), true));
        var after = Open("read") + "\n" + Param("path", "a") + "<" + "para";
        Assert.Equal(ToolInvoke.Broken, ToolInvoke.BlockEnd(after, 0, Defs(), new WorkBudget(), true)!.Value);
    }

    [Fact]
    public void BlockEnd_Reads_A_Strict_Value_That_Holds_The_Parameter_Close_Tag()
    {
        var inner = "{\"t\":\"x" + ToolFrame.ParameterClose + "y\"}";
        var text = Open("f") + "\n" + Param("o", inner) + "\n" + ToolInvoke.End;
        var end = ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget());
        Assert.NotNull(end);
        Assert.Equal(text.Length - ToolInvoke.End.Length, end!.Value);
    }

    [Fact]
    public void BlockEnd_Breaks_On_A_Non_Strict_Value_That_Holds_The_Parameter_Close_Tag()
    {
        // Only a strict tool's value is read structurally: for any other tool the first parameter close ends it, and
        // what follows is text that left the form after a parameter tag.
        var inner = "a" + ToolFrame.ParameterClose + "b";
        var text = Open("read") + "\n" + Param("path", inner) + "\n" + ToolInvoke.End;
        Assert.Equal(ToolInvoke.Broken, ToolInvoke.BlockEnd(text, 0, Defs(), new WorkBudget())!.Value);
    }
}