using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the tool-call parser (server/tool_output.py): calls, prose, the invoke form, the content fallback and
// its reason codes, the request's tool policy, streaming, and the open-call guard. Tag text is built from the
// scanners' constants so no literal tag appears in this source.
public class ToolOutputTests
{
    private static Dictionary<string, object?> Dict(params (string K, object? V)[] pairs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    private static Dictionary<string, object?> Schema(string type) => Dict(("type", type));

    private static Dictionary<string, object?> FnDef(string name, Dictionary<string, object?> parameters, bool? strict = null)
    {
        var fn = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = name, ["parameters"] = parameters };
        if (strict is not null) fn["strict"] = strict;
        return fn;
    }

    private static IReadOnlyList<object?> Tools(params Dictionary<string, object?>[] functions) =>
        functions.Select(f => (object?)Dict(("type", "function"), ("function", f))).ToList();

    // A tool "read" with a string "path", an integer "offset" and an object "flags".
    private static Dictionary<string, object?> ReadFn() => FnDef("read", Dict(("type", "object"),
        ("properties", Dict(("path", Schema("string")), ("offset", Schema("integer")),
            ("flags", Dict(("type", "object"), ("properties", Dict())))))));

    // The same tool advertising a required "limit" the model never sends: a schema-only failure.
    private static Dictionary<string, object?> LooseFn() => FnDef("read", Dict(("type", "object"),
        ("properties", Dict(("offset", Schema("integer")))), ("required", new List<object?> { "limit" })));

    private static Request Req(IReadOnlyList<object?>? tools = null, object? choice = null, bool parallel = true) => new()
    {
        Kind = "chat", Model = "crucible", MaxTokens = 100,
        Tools = tools ?? [], ToolChoice = choice ?? "auto", ParallelToolCalls = parallel,
    };

    private static string Fn(string name) => "<" + "function=" + name + ">";

    private static string Param(string key, string value) =>
        ToolFrame.ParameterOpen + key + ">" + value + ToolFrame.ParameterClose;

    private static string Call(params string[] parts) =>
        ToolFrame.Start + "\n" + string.Join("\n", parts) + "\n" + ToolFrame.FunctionClose + "\n" + ToolFrame.End;

    private static string ReadCall() => Call(Fn("read"), Param("path", "\na.py\n"));

    private static string Invoke(string name, params (string Key, string Value)[] parameters) =>
        ToolInvoke.Start + " name=\"" + name + "\">\n"
        + string.Join("\n", parameters.Select(p =>
            "<" + "parameter name=\"" + p.Key + "\">" + p.Value + ToolFrame.ParameterClose))
        + "\n" + ToolInvoke.End;

    // Prose that names the invoke start tag without opening a block.
    private static string ProseInvoke(string name) => ToolInvoke.Start + " name=\"" + name + "\">";

    private static string CallName(Dictionary<string, object?> call) =>
        (string)((Dictionary<string, object?>)call["function"]!)["name"]!;

    private static string CallArguments(Dictionary<string, object?> call) =>
        (string)((Dictionary<string, object?>)call["function"]!)["arguments"]!;

    private static List<Dictionary<string, object?>> EntriesOf(Dictionary<string, object?> message) =>
        message.TryGetValue("tool_calls", out var value) && value is List<object?> list
            ? list.Select(e => (Dictionary<string, object?>)e!).ToList()
            : [];

    private static string[] CallsOf(Dictionary<string, object?> message) =>
        EntriesOf(message).Select(c => CallName(c) + CallArguments(c)).ToArray();

    private static string[] SentArguments(List<Dictionary<string, object?>> deltas)
    {
        var sent = new List<string>();
        foreach (var delta in deltas)
            foreach (var item in (List<object?>)delta["tool_calls"]!)
            {
                var entry = (Dictionary<string, object?>)item!;
                var index = (int)(long)entry["index"]!;
                while (sent.Count <= index) sent.Add("");
                sent[index] += (string)((Dictionary<string, object?>)entry["function"]!)["arguments"]!;
            }
        return sent.ToArray();
    }

    private sealed record Result(string Finish, object? Content, string[] Calls, bool Fallback, string? Invalid,
        List<string> Unchecked, string Streamed);

    // One reply, fed whole or in pieces, plain or streamed: the finish, the content, the calls as name+arguments,
    // the fallback and its code. As in the Python suite, a reply that parses also checks that the joined stream
    // deltas equal the final arguments and that the streamed content prefixes the message content.
    private static Result Run(Request request, string raw, int? piece = null, bool stream = false)
    {
        var output = new ToolOutput(request, stream);
        var pieces = piece is null ? new[] { raw } : Pieces(raw, piece.Value);
        var streamed = "";
        var deltas = new List<Dictionary<string, object?>>();
        foreach (var part in pieces)
        {
            streamed += output.Feed(part);
            deltas.AddRange(output.TakeDeltas());
        }
        var finished = output.Finish("stop");
        deltas.AddRange(finished.Deltas);
        if (!output.Fallback)
        {
            Assert.Equal(SentArguments(deltas), EntriesOf(finished.Message).Select(CallArguments).ToArray());
            Assert.StartsWith(streamed, finished.Message["content"] as string ?? "");
        }
        return new Result(finished.Reason, finished.Message["content"], CallsOf(finished.Message), output.Fallback,
            output.Invalid, output.Unchecked, streamed);
    }

    private static IEnumerable<string> Pieces(string raw, int size)
    {
        for (var i = 0; i < raw.Length; i += size) yield return raw[i..Math.Min(i + size, raw.Length)];
    }

    private static bool OpenCallOf(string raw)
    {
        var output = new ToolOutput(Req(Tools(ReadFn())));
        output.Feed(raw);
        return output.OpenCall();
    }

    [Fact]
    public void A_Complete_Call_Becomes_A_Tool_Call()
    {
        var result = Run(Req(Tools(ReadFn())), ReadCall());
        Assert.Equal("tool_calls", result.Finish);
        Assert.Null(result.Content);
        Assert.Equal(new[] { "read{\"path\":\"a.py\"}" }, result.Calls);
        Assert.False(result.Fallback);
        Assert.Null(result.Invalid);
    }

    [Fact]
    public void Prose_Before_A_Call_Stays_Content()
    {
        var result = Run(Req(Tools(ReadFn())), "I will read.\n" + ReadCall());
        Assert.Equal("tool_calls", result.Finish);
        Assert.Equal("I will read.\n", result.Content);
        Assert.Equal(new[] { "read{\"path\":\"a.py\"}" }, result.Calls);
    }

    [Fact]
    public void Two_Calls_Are_Parsed_In_Order()
    {
        var result = Run(Req(Tools(ReadFn())), ReadCall() + "\n" +
            Call(Fn("read"), Param("path", "\nb.py\n"), Param("offset", "\n1\n")));
        Assert.Equal(new[] { "read{\"path\":\"a.py\"}", "read{\"path\":\"b.py\",\"offset\":1}" }, result.Calls);
        Assert.Null(result.Content);
    }

    [Fact]
    public void Prose_Naming_The_Invoke_Tag_Is_Content()
    {
        var raw = "Claude writes " + ProseInvoke("read") + " blocks. Done.";
        var result = Run(Req(Tools(ReadFn())), raw);
        Assert.Equal("stop", result.Finish);
        Assert.Equal(raw, result.Content);
        Assert.Empty(result.Calls);
        Assert.False(result.Fallback);
    }

    [Fact]
    public void An_Invoke_Form_Block_Is_A_Call()
    {
        var raw = "I will read.\n" + Invoke("read", ("path", "\na.py\n"), ("offset", "\n4\n"));
        var result = Run(Req(Tools(ReadFn())), raw);
        Assert.Equal("tool_calls", result.Finish);
        Assert.Equal("I will read.\n", result.Content);
        Assert.Equal(new[] { "read{\"path\":\"a.py\",\"offset\":4}" }, result.Calls);
    }

    [Fact]
    public void Text_After_A_Call_Falls_Back()
    {
        var raw = ReadCall() + " done";
        var result = Run(Req(Tools(ReadFn())), raw);
        Assert.Equal("stop", result.Finish);
        Assert.Equal(raw, result.Content);
        Assert.True(result.Fallback);
        Assert.Equal("unexpected_text", result.Invalid);
    }

    [Fact]
    public void An_Incomplete_Start_Tag_At_The_End_Falls_Back()
    {
        var result = Run(Req(Tools(ReadFn())), "Use " + ToolFrame.Start[..5]);
        Assert.Equal("stop", result.Finish);
        Assert.Equal("Use " + ToolFrame.Start[..5], result.Content);
        Assert.True(result.Fallback);
        Assert.Equal("incomplete_call", result.Invalid);
    }

    [Fact]
    public void An_Unknown_Function_Passes_Through_With_Its_Reason_Code()
    {
        var result = Run(Req(Tools(ReadFn())), Call(Fn("rm_rf"), Param("p", "\nx\n")));
        Assert.Equal("tool_calls", result.Finish);
        Assert.Equal(new[] { "rm_rf{\"p\":\"x\"}" }, result.Calls);
        Assert.False(result.Fallback);
        Assert.Equal(new List<string> { "unknown_function" }, result.Unchecked);
    }

    [Fact]
    public void A_Schema_Only_Failure_Goes_Out_As_A_Call()
    {
        var result = Run(Req(Tools(LooseFn())), Call(Fn("read"), Param("offset", "\n4\n")));
        Assert.Equal("tool_calls", result.Finish);
        Assert.Equal(new[] { "read{\"offset\":4}" }, result.Calls);
        Assert.False(result.Fallback);
        Assert.Equal(new List<string> { "schema_mismatch" }, result.Unchecked);
    }

    [Fact]
    public void Tool_Choice_None_Forbids_Calls()
    {
        var result = Run(Req(Tools(ReadFn()), choice: "none"), ReadCall());
        Assert.Equal("stop", result.Finish);
        Assert.True(result.Fallback);
        Assert.Equal("tool_choice", result.Invalid);
    }

    [Fact]
    public void Tool_Choice_Required_Needs_A_Call()
    {
        var result = Run(Req(Tools(ReadFn()), choice: "required"), "Just talking.");
        Assert.Equal("stop", result.Finish);
        Assert.True(result.Fallback);
        Assert.Equal("tool_choice", result.Invalid);
    }

    [Fact]
    public void A_Named_Choice_Requires_That_Function()
    {
        var choice = Dict(("type", "function"), ("function", Dict(("name", "other"))));
        var result = Run(Req(Tools(ReadFn()), choice: choice), ReadCall());
        Assert.True(result.Fallback);
        Assert.Equal("tool_choice", result.Invalid);
    }

    [Fact]
    public void Parallel_Off_Permits_One_Call_Only()
    {
        var result = Run(Req(Tools(ReadFn()), parallel: false), ReadCall() + "\n" + ReadCall());
        Assert.True(result.Fallback);
        Assert.Equal("parallel_calls", result.Invalid);
    }

    [Fact]
    public void Streaming_Sends_Deltas_That_Join_To_The_Final_Arguments()
    {
        var raw = Call(Fn("read"), Param("path", "\na.py\n"), Param("offset", "\n4\n"), Param("flags", "\n{}\n"));
        var whole = Run(Req(Tools(ReadFn())), raw);
        foreach (var piece in new int?[] { null, 1, 3 })
        {
            var streamed = Run(Req(Tools(ReadFn())), raw, piece, stream: true);
            Assert.Equal(whole.Calls, streamed.Calls);
            Assert.Equal(whole.Content, streamed.Content);
        }
    }

    [Fact]
    public void Invoke_Form_Calls_Go_Out_Whole_When_The_Output_Ends()
    {
        var output = new ToolOutput(Req(Tools(ReadFn())), stream: true);
        output.Feed(Invoke("read", ("path", "\na.py\n")));
        Assert.Empty(output.TakeDeltas());          // the stream reads the checkpoint form only
        var finished = output.Finish("stop");
        Assert.Equal("tool_calls", finished.Reason);
        Assert.NotEmpty(finished.Deltas);
    }

    [Fact]
    public void OpenCall_Tracks_An_Unclosed_Block()
    {
        Assert.True(OpenCallOf(ReadCall()[..^3]));                       // cut inside the end tag
        Assert.False(OpenCallOf(ReadCall()));                            // closed
        Assert.True(OpenCallOf(Invoke("read", ("path", "\na.py\n"))[..^4]));
        Assert.False(OpenCallOf("See " + ProseInvoke("x") + " text."));  // prose that names the tag
        Assert.False(OpenCallOf("Use " + ToolFrame.Start[..5]));         // prose before any start tag
    }

    [Fact]
    public void Feeding_In_Pieces_Gives_The_Same_Result()
    {
        foreach (var raw in new[] { ReadCall(), "I will read.\n" + ReadCall(), "Claude writes " + ProseInvoke("read") + " ok." })
        {
            var whole = Run(Req(Tools(ReadFn())), raw);
            foreach (var piece in new[] { 1, 3, 7 })
            {
                var streamed = Run(Req(Tools(ReadFn())), raw, piece);
                Assert.Equal(whole.Finish, streamed.Finish);
                Assert.Equal(whole.Content, streamed.Content);
                Assert.Equal(whole.Calls, streamed.Calls);
                Assert.Equal(whole.Fallback, streamed.Fallback);
                Assert.Equal(whole.Invalid, streamed.Invalid);
            }
        }
    }
}