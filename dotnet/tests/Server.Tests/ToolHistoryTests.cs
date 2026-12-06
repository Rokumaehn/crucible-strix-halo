using System.Text.Json;
using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for OpenAI tool history normalization: server/json_values.py history_arguments / json_arguments and
// server/tool_requests.py history_calls / normalize_message / chat_messages. The validators take convention
// values, so most cases build them directly; the rendered-prompt parity for these histories lives in
// ModelTokenizerTests (the history_* scenarios of template_scenarios.json).
public class ToolHistoryTests
{
    private const string Model = "qwen";

    // One history message as the convention form normalize_message consumes.
    private static Dictionary<string, object?> Msg(params (string Key, object? Value)[] fields)
    {
        var message = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in fields) message[key] = value;
        return message;
    }

    private static Dictionary<string, object?> Call(string id, string name, object? arguments) =>
        Msg(("id", id), ("type", "function"), ("function", Msg(("name", name), ("arguments", arguments))));

    private static List<object?> Calls(params Dictionary<string, object?>[] calls) => calls.Select(c => (object?)c).ToList();

    // JsonFromElement.From detaches every value it builds, so the parsed document can go out of scope here.
    private static object? Value(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return JsonFromElement.From(doc.RootElement);
    }

    // Text embedded inside a JSON string, escaped the way JSON needs.
    private static string InJson(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static Request Chat(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateChat(doc.RootElement, Model);
    }

    private static ApiError ChatError(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Assert.Throws<ApiError>(() => RequestValidator.ValidateChat(doc.RootElement, Model));
    }

    private static Dictionary<string, object?> Dict(object? value) => (Dictionary<string, object?>)value!;

    private const string ReadTool =
        """{"type":"function","function":{"name":"read","description":"Read a file","parameters":{"type":"object","properties":{"path":{"type":"string"}}}}}""";

    [Fact]
    public void Arguments_Keep_The_Json_Kinds_And_Reject_Duplicates()
    {
        var args = Dict(JsonValue.Arguments("""{"a":1,"b":2.5,"c":true,"d":null,"e":[1,"x"]}""", "messages"));
        Assert.Equal(1L, args["a"]);
        Assert.Equal(2.5, args["b"]);
        Assert.Equal(true, args["c"]);
        Assert.Null(args["d"]);
        Assert.Equal(new object?[] { 1L, "x" }, (List<object?>)args["e"]!);

        Assert.Contains("without duplicate fields", Assert.Throws<ApiError>(
            () => JsonValue.Arguments("""{"a":1,"a":2}""", "messages")).Message);
        Assert.Contains("without duplicate fields", Assert.Throws<ApiError>(
            () => JsonValue.Arguments("""{"a":NaN}""", "messages")).Message);
        Assert.Contains("must be a JSON object", Assert.Throws<ApiError>(
            () => JsonValue.Arguments("[1,2]", "messages")).Message);
    }

    [Fact]
    public void Arguments_Close_The_Prefixes_A_Stream_Leaves_Behind()
    {
        Assert.Empty(Dict(JsonValue.HistoryArguments("", "messages")));
        // A cut after a value closes with }, and a cut inside a string value closes with "} .
        Assert.Equal("a", Dict(JsonValue.HistoryArguments("{\"path\":\"a", "messages"))["path"]);
        Assert.Equal("a\"", Dict(JsonValue.HistoryArguments("{\"path\":\"a\\\"", "messages"))["path"]);
        // An empty prefix is the whole of a call that streamed nothing.
        Assert.Empty(Dict(JsonValue.HistoryArguments(Value("\"\""), "messages")));
    }

    [Theory]
    [InlineData("{\"path\":\"a\\")]                 // a lone trailing backslash escapes the closing brace
    [InlineData("{\"path\":\"a\" \"b\"}")]          // two values with no comma
    [InlineData("{\"path\":\"a\",\"path\":\"b\"}")] // a duplicate field
    [InlineData("[1")]                              // not an object at all
    [InlineData("{\"path\":")]                      // a value that never started
    [InlineData("{\"path\"")]                       // a key with no colon
    [InlineData("{\"path\":\"a\"}}")]               // one brace too many
    [InlineData(" ")]                               // whitespace is not a prefix of an object
    [InlineData("{\"path\":\"a\",")]                // a trailing comma
    public void Arguments_Refuse_What_No_Stream_Produces(string arguments) =>
        Assert.Throws<ApiError>(() => JsonValue.HistoryArguments(arguments, "messages"));

    [Fact]
    public void Arguments_Also_Take_A_Value_That_Is_Not_Text()
    {
        Assert.Equal(1L, Dict(JsonValue.HistoryArguments(Value("""{"a":1}"""), "messages"))["a"]);
        Assert.Throws<ApiError>(() => JsonValue.HistoryArguments(5L, "messages"));
    }

    [Fact]
    public void History_Calls_Are_Normalized_To_Id_Type_Function()
    {
        var calls = ToolRequests.HistoryCalls(Calls(Call("c1", "read", "{\"path\":\"a\"}")));
        var call = Dict(calls[0]);
        Assert.Equal(new[] { "id", "type", "function" }, call.Keys.ToArray());
        Assert.Equal("c1", call["id"]);
        Assert.Equal("function", call["type"]);
        var fn = Dict(call["function"]);
        Assert.Equal(new[] { "name", "arguments" }, fn.Keys.ToArray());
        Assert.Equal("read", fn["name"]);
        Assert.Equal("a", Dict(fn["arguments"])["path"]);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("not a list")]
    [InlineData("item not an object")]
    [InlineData("wrong type")]
    [InlineData("no type")]
    [InlineData("empty id")]
    [InlineData("bad name")]
    [InlineData("no arguments")]
    [InlineData("extra function field")]
    [InlineData("extra call field")]
    public void Malformed_History_Calls_Are_Refused_As_Invalid_Tool_Call_History(string shape)
    {
        object? value = shape switch
        {
            "empty" => new List<object?>(),
            "not a list" => 5L,
            "item not an object" => new List<object?> { 1L },
            "wrong type" => Calls(Msg(("id", "c"), ("type", "bogus"), ("function", Msg(("name", "f"), ("arguments", "{}"))))),
            "no type" => Calls(Msg(("id", "c"), ("function", Msg(("name", "f"), ("arguments", "{}"))))),
            "empty id" => Calls(Msg(("id", ""), ("type", "function"), ("function", Msg(("name", "f"), ("arguments", "{}"))))),
            "bad name" => Calls(Call("c", "bad name", "{}")),
            "no arguments" => Calls(Msg(("id", "c"), ("type", "function"), ("function", Msg(("name", "f"))))),
            "extra function field" => Calls(Msg(("id", "c"), ("type", "function"),
                ("function", Msg(("name", "f"), ("arguments", "{}"), ("x", 1L))))),
            _ => Calls(Msg(("id", "c"), ("type", "function"), ("function", Msg(("name", "f"), ("arguments", "{}"))), ("x", 1L))),
        };
        var error = Assert.Throws<ApiError>(() => ToolRequests.HistoryCalls(value));
        Assert.Equal("invalid_tool_call_history", error.Code);
        Assert.Equal("messages", error.Param);
    }

    [Fact]
    public void A_History_Call_Id_Must_Fit_Within_256_Characters()
    {
        Assert.Equal("invalid_tool_call_history", Assert.Throws<ApiError>(() => ToolRequests.HistoryCalls(
            Calls(Msg(("id", new string('x', 257)), ("type", "function"), ("function", Msg(("name", "f"), ("arguments", "{}"))))))).Code);
        Assert.Single(ToolRequests.HistoryCalls(
            Calls(Msg(("id", new string('y', 256)), ("type", "function"), ("function", Msg(("name", "f"), ("arguments", "{}")))))));
    }

    [Fact]
    public void Reasoning_Aliases_Reconcile_To_One_Field()
    {
        Assert.Equal("think", ToolRequests.NormalizeMessage(
            Msg(("role", "assistant"), ("content", "hi"), ("reasoning", "think")), 1)["reasoning_content"]);
        Assert.Equal("think", ToolRequests.NormalizeMessage(
            Msg(("role", "assistant"), ("content", "hi"), ("reasoning_content", "think")), 1)["reasoning_content"]);
        // The same text under both names is one value; an empty or null one counts as absent.
        Assert.Equal("t", ToolRequests.NormalizeMessage(Msg(("role", "assistant"), ("content", "hi"),
            ("reasoning", "t"), ("reasoning_content", "t")), 1)["reasoning_content"]);
        Assert.Equal("", ToolRequests.NormalizeMessage(
            Msg(("role", "assistant"), ("content", "hi"), ("reasoning", null)), 1)["reasoning_content"]);

        Assert.Contains("different text", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "assistant"), ("content", "hi"), ("reasoning", "a"), ("reasoning_content", "b")), 1)).Message);
        Assert.Contains("must be a string", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "user"), ("content", "hi"), ("reasoning", 5L)), 1)).Message);
    }

    [Fact]
    public void Content_Part_Lists_Join_To_Their_Text()
    {
        Assert.Equal("One half", ToolRequests.NormalizeMessage(Msg(("role", "user"), ("content", new List<object?>
        {
            Msg(("type", "text"), ("text", "One ")), Msg(("type", "text"), ("text", "half")),
        })), 0)["content"]);
        Assert.Contains("Only text message content", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "user"), ("content", new List<object?> { Msg(("type", "image_url"), ("image_url", "data:image/png;base64,AA")) })), 0)).Message);
        Assert.Contains("must be text or a list", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "user"), ("content", 5L)), 0)).Message);
    }

    [Fact]
    public void An_Assistant_Call_With_No_Content_Keeps_An_Empty_One()
    {
        var message = ToolRequests.NormalizeMessage(
            Msg(("role", "assistant"), ("content", null), ("tool_calls", Calls(Call("c", "f", "{}")))), 1);
        Assert.Equal("", message["content"]);
        Assert.Single((List<object?>)message["tool_calls"]!);
        // Only an assistant message with calls may omit its content; anywhere else null is not text.
        Assert.Contains("must be text or a list", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "user"), ("content", null)), 0)).Message);
    }

    [Fact]
    public void Unknown_Fields_And_Role_Order_Are_Refused()
    {
        Assert.Contains("has unsupported fields", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "user"), ("content", "hi"), ("extra", 1L)), 0)).Message);
        // tool_call_id and name belong to a tool message only.
        Assert.Contains("has unsupported fields", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "user"), ("content", "hi"), ("tool_call_id", "c")), 0)).Message);
        Assert.Contains("use system first", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "system"), ("content", "hi")), 1)).Message);
        Assert.Contains("use system first", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "bogus"), ("content", "hi")), 0)).Message);
        Assert.Contains("must be an object", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(5L, 0)).Message);
    }

    [Fact]
    public void A_Tool_Message_Needs_Its_Call_Id()
    {
        Assert.Contains("needs a tool_call_id", Assert.Throws<ApiError>(() => ToolRequests.NormalizeMessage(
            Msg(("role", "tool"), ("content", "ok")), 1)).Message);
        var message = ToolRequests.NormalizeMessage(
            Msg(("role", "tool"), ("tool_call_id", "c"), ("name", "f"), ("content", "ok")), 1);
        Assert.Equal("c", message["tool_call_id"]);
        Assert.Equal("f", message["name"]);
    }

    [Fact]
    public void A_Complete_Tool_Round_Trip_Is_Accepted()
    {
        var messages = ToolRequests.ChatMessages(new List<object?>
        {
            Msg(("role", "user"), ("content", "Read")),
            Msg(("role", "assistant"), ("content", null), ("tool_calls", Calls(Call("c1", "read", "{\"path\":\"a\"}")))),
            Msg(("role", "tool"), ("tool_call_id", "c1"), ("name", "read"), ("content", "body")),
            Msg(("role", "user"), ("content", "Thanks")),
        });
        Assert.Equal(4, messages.Count);
        var call = Dict(((List<object?>)Dict(messages[1])["tool_calls"]!)[0]);
        Assert.Equal("c1", call["id"]);
        Assert.Equal("a", Dict(Dict(call["function"])["arguments"])["path"]);
        Assert.Equal("c1", Dict(messages[2])["tool_call_id"]);
        Assert.Equal("body", Dict(messages[2])["content"]);
    }

    [Fact]
    public void Every_Result_Must_Match_The_Call_That_Asked_For_It()
    {
        var user = Msg(("role", "user"), ("content", "Read"));
        var asking = Msg(("role", "assistant"), ("content", null), ("tool_calls", Calls(Call("c", "read", "{}"))));
        var result = Msg(("role", "tool"), ("tool_call_id", "c"), ("content", "x"));

        Assert.Contains("must match one pending", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(new List<object?>
        { user, Msg(("role", "tool"), ("tool_call_id", "missing"), ("content", "x")) })).Message);
        // A result whose name disagrees with the call it answers is not that call's result.
        Assert.Contains("must match one pending", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(new List<object?>
        { user, asking, Msg(("role", "tool"), ("tool_call_id", "c"), ("name", "other"), ("content", "x")) })).Message);
        Assert.Contains("before the next conversation message", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(
            new List<object?> { user, asking, user })).Message);
        Assert.Contains("without tool results", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(
            new List<object?> { user, asking })).Message);
        Assert.Contains("must be unique", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(new List<object?>
        { user, Msg(("role", "assistant"), ("content", null), ("tool_calls", Calls(Call("c", "read", "{}"), Call("c", "read", "{}")))), result })).Message);
    }

    [Fact]
    public void Messages_Need_A_User_Query_And_A_Nonempty_List()
    {
        Assert.Contains("nonempty list", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(new List<object?>())).Message);
        Assert.Contains("nonempty list", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(null)).Message);
        Assert.Contains("must contain a user query", Assert.Throws<ApiError>(() => ToolRequests.ChatMessages(
            new List<object?> { Msg(("role", "assistant"), ("content", "Hello")) })).Message);
    }

    [Fact]
    public void Chat_Normalizes_The_Tool_History()
    {
        var request = Chat("{\"messages\":[" +
            "{\"role\":\"user\",\"content\":\"Read\"}," +
            "{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\"," +
            $"\"function\":{{\"name\":\"read\",\"arguments\":\"{InJson("{\"path\":\"a\"}")}\"}}}}]}}," +
            "{\"role\":\"tool\",\"tool_call_id\":\"c1\",\"content\":\"body\"}]," +
            "\"tools\":[" + ReadTool + "]}");
        Assert.Equal(3, request.Messages.Count);
        var call = Dict(((List<object?>)Dict(request.Messages[1])["tool_calls"]!)[0]);
        Assert.Equal("c1", call["id"]);
        Assert.Equal("a", Dict(Dict(call["function"])["arguments"])["path"]);
        Assert.Equal("body", Dict(request.Messages[2])["content"]);
    }

    [Fact]
    public void Chat_Refuses_Bad_Tool_History()
    {
        // Mirrors server/tests/test_tools.py test_reject_bad_history.
        string Body(string arguments) => "{\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}," +
            "{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"x\",\"type\":\"function\"," +
            $"\"function\":{{\"name\":\"read\",\"arguments\":\"{InJson(arguments)}\"}}}}]}}]}}";

        Assert.Throws<ApiError>(() => Chat("{\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}," +
            "{\"role\":\"tool\",\"tool_call_id\":\"missing\",\"content\":\"bad\"}]}"));
        foreach (var arguments in new[] { "{\"path\":\"a\",\"path\":\"b\"}", "{\"path\":NaN}" })
            Assert.Throws<ApiError>(() => Chat(Body(arguments)));
    }

    [Fact]
    public void Chat_Requires_Messages()
    {
        Assert.Contains("nonempty list", ChatError("{\"max_tokens\":8}").Message);
        Assert.Contains("Use messages for chat requests.", ChatError("{\"prompt\":\"hi\",\"messages\":[]}").Message);
    }
}