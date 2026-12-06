using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the streaming tool-call reader (server/tool_stream.py): what goes out while the model writes, that the
// joined deltas equal the arguments the final parser returns, and that a policy or structural problem stops the
// stream. The stream is fed the whole accumulated text each time, as ToolOutput.advance does. Tag text is built from
// the scanners' constants so no literal tag appears in this source.
public class ToolCallStreamTests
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

    private static Request Req(object? choice = null, bool parallel = true) => new()
    {
        Kind = "chat", Model = "crucible", MaxTokens = 100,
        ToolChoice = choice ?? "auto", ParallelToolCalls = parallel,
    };

    private static string Fn(string name) => "<" + "function=" + name + ">";

    private static string Param(string key, string value) =>
        ToolFrame.ParameterOpen + key + ">" + value + ToolFrame.ParameterClose;

    private static string Call(params string[] parameters) =>
        ToolFrame.Start + "\n" + string.Join("\n", parameters) + "\n" + ToolFrame.FunctionClose + "\n" + ToolFrame.End;

    private static string ReadCall() =>
        Call(Fn("read"), Param("path", "\na.py\n"), Param("offset", "\n4\n"), Param("flags", "\n{}\n"));

    private static List<Dictionary<string, object?>> Entries(List<Dictionary<string, object?>> deltas) =>
        deltas.SelectMany(d => (List<object?>)d["tool_calls"]!).Select(e => (Dictionary<string, object?>)e!).ToList();

    private static string Joined(IEnumerable<Dictionary<string, object?>> deltas) =>
        string.Concat(Entries(deltas.ToList()).Select(e => (string)((Dictionary<string, object?>)e["function"]!)["arguments"]!));

    private static string Arguments(Dictionary<string, object?> entry) =>
        (string)((Dictionary<string, object?>)entry["function"]!)["arguments"]!;

    // Feed the accumulated text piece by piece, as ToolOutput.advance does between tokens.
    private static List<Dictionary<string, object?>> Streamed(ToolCallStream stream, string text, int step)
    {
        var deltas = new List<Dictionary<string, object?>>();
        for (var end = step; end < text.Length; end += step) deltas.AddRange(stream.Advance(text[..end]));
        deltas.AddRange(stream.Advance(text));   // the last piece completes the text, as the final token does
        return deltas;
    }

    [Fact]
    public void Advance_Sends_The_Id_And_Name_First_Then_The_Arguments()
    {
        var deltas = new ToolCallStream(Req(), Defs()).Advance(ReadCall());
        var entries = Entries(deltas);
        Assert.Equal((long)0, entries[0]["index"]);
        Assert.StartsWith("call_", (string)entries[0]["id"]!);
        Assert.Equal("function", entries[0]["type"]);
        Assert.Equal("read", ((Dictionary<string, object?>)entries[0]["function"]!)["name"]);
        Assert.Equal("", Arguments(entries[0]));
        Assert.Equal("{\"path\":\"a.py\",\"offset\":4,\"flags\":{}}", Joined(deltas));
    }

    [Fact]
    public void Streaming_In_Pieces_Gives_The_Same_Joined_Arguments()
    {
        var text = ReadCall();
        var whole = Joined(new ToolCallStream(Req(), Defs()).Advance(text));
        Assert.Equal("{\"path\":\"a.py\",\"offset\":4,\"flags\":{}}", whole);
        foreach (var step in new[] { 1, 3, 7 })
            Assert.Equal(whole, Joined(Streamed(new ToolCallStream(Req(), Defs()), text, step)));
    }

    [Fact]
    public void A_String_Parameter_Goes_Out_As_It_Arrives()
    {
        var parts = new[] { ToolFrame.Start + "\n" + Fn("read") + "\n" + ToolFrame.ParameterOpen + "path>",
                            "\nhello", " world", ToolFrame.ParameterClose + "\n" + ToolFrame.FunctionClose + "\n" + ToolFrame.End };
        var text = "";
        var stream = new ToolCallStream(Req(), Defs());
        var deltas = new List<Dictionary<string, object?>>();
        foreach (var part in parts)
        {
            text += part;
            deltas.AddRange(stream.Advance(text));
        }
        Assert.Equal(new[] { "", "{\"path\":\"", "hello", " world", "\"", "}" }, Entries(deltas).Select(Arguments).ToArray());
        Assert.Equal("{\"path\":\"hello world\"}", Joined(deltas));
    }

    [Fact]
    public void A_Non_String_Parameter_Goes_Out_Whole_When_It_Closes()
    {
        var text = ToolFrame.Start + "\n" + Fn("read") + "\n" + ToolFrame.ParameterOpen + "offset>\n4";
        var stream = new ToolCallStream(Req(), Defs());
        var deltas = stream.Advance(text);
        var entries = Entries(deltas);
        Assert.Single(entries);
        Assert.Equal("", Arguments(entries[0]));          // the value has not closed: only the id and name went out
        deltas.AddRange(stream.Advance(text + ToolFrame.ParameterClose));
        Assert.Equal("{\"offset\":4", Joined(deltas.Skip(1)));   // the closing brace waits for the whole call
        var whole = text + ToolFrame.ParameterClose + "\n" + ToolFrame.FunctionClose + "\n" + ToolFrame.End;
        deltas.AddRange(stream.Advance(whole));
        Assert.Equal("{\"offset\":4}", Joined(deltas));
    }

    [Fact]
    public void Policy_Stops_The_Stream_Before_The_First_Delta()
    {
        Assert.Empty(new ToolCallStream(Req(choice: "none"), Defs()).Advance(ReadCall()));
        Assert.Empty(new ToolCallStream(Req(), Defs()).Advance(Call(Fn("rm_rf"), Param("p", "\nx\n"))));
        Assert.Empty(new ToolCallStream(Req(choice: Dict(("type", "function"),
            ("function", Dict(("name", "other"))))), Defs()).Advance(ReadCall()));
    }

    [Fact]
    public void Parallel_Off_Stops_The_Second_Call()
    {
        var stream = new ToolCallStream(Req(parallel: false), Defs());
        var deltas = stream.Advance(ReadCall() + "\n" + ReadCall());
        Assert.Equal("{\"path\":\"a.py\",\"offset\":4,\"flags\":{}}", Joined(deltas));
        Assert.Single(stream.Calls);
    }

    [Fact]
    public void Text_That_Leaves_The_Form_Stops_The_Stream()
    {
        var bad = ToolFrame.Start + "\n" + Fn("read") + "\noops";
        var stream = new ToolCallStream(Req(), Defs());
        Assert.Single(Entries(stream.Advance(bad)));      // the id and name went out before the fault
        Assert.Empty(stream.Advance(bad + " more"));      // stopped: nothing more is sent
    }

    [Fact]
    public void A_Strict_Value_Holding_The_Parameter_Close_Tag_Streams_Whole()
    {
        var inner = "{\"t\":\"x" + ToolFrame.ParameterClose + "y\"}";
        var deltas = new ToolCallStream(Req(), StrictDefs()).Advance(Call(Fn("f"), Param("o", "\n" + inner + "\n")));
        Assert.Equal("{\"o\":{\"t\":\"x" + ToolFrame.ParameterClose + "y\"}}", Joined(deltas));
    }

    [Fact]
    public void A_Raw_String_Value_Is_Read_To_Its_Parameter_Close_Not_To_The_Call_End()
    {
        // The call end tag inside a raw value does not cut the value: its reader ends it at the parameter close.
        var deltas = new ToolCallStream(Req(), StrictDefs())
            .Advance(Call(Fn("f"), Param("s", "\na" + ToolFrame.End + "b\n")));
        Assert.Equal("{\"s\":\"a" + ToolFrame.End + "b\"}", Joined(deltas));
    }

    [Fact]
    public void A_Raw_String_Parameter_Streams_As_Text()
    {
        var deltas = new ToolCallStream(Req(), StrictDefs()).Advance(Call(Fn("f"), Param("s", "\nhello\n")));
        Assert.Equal("{\"s\":\"hello\"}", Joined(deltas));
    }
}