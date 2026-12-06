using System.Text.Json;
using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for OpenAI tool definition/choice validation (server/tool_requests.py validate_tools /
// validate_choice) driven through the chat request validator, plus the schema work budget shared across
// every function in one request.
public class ToolRequestTests
{
    private const string Model = "qwen";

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

    private static string Tools(string toolsJson, string extra = "") =>
        $"{{\"messages\":[{{\"role\":\"user\",\"content\":\"hi\"}}],\"tools\":{toolsJson}{(extra.Length == 0 ? "" : "," + extra)}}}";

    private static Dictionary<string, object?> Fn(Request r, int index = 0) =>
        (Dictionary<string, object?>)((Dictionary<string, object?>)r.Tools[index]!)["function"]!;

    [Fact]
    public void Chat_Fills_Default_Parameters()
    {
        var r = Chat(Tools("""[{"type":"function","function":{"name":"f"}}]"""));
        var tool = (Dictionary<string, object?>)r.Tools[0]!;
        Assert.Equal("function", tool["type"]);
        var ps = (Dictionary<string, object?>)Fn(r)["parameters"]!;
        Assert.Equal("object", ps["type"]);
        Assert.Empty((Dictionary<string, object?>)ps["properties"]!);
    }

    [Fact]
    public void Chat_Preserves_Description_And_Strict()
    {
        var r = Chat(Tools("""[{"type":"function","function":{"name":"g","description":"desc","strict":true,"parameters":{"type":"object","properties":{"a":{"type":"string"}}}}}]"""));
        var fn = Fn(r);
        Assert.Equal("desc", fn["description"]);
        Assert.Equal(true, fn["strict"]);
        var props = (Dictionary<string, object?>)((Dictionary<string, object?>)fn["parameters"]!)["properties"]!;
        Assert.Equal("string", ((Dictionary<string, object?>)props["a"]!)["type"]);
    }

    [Fact]
    public void Chat_Rejects_Malformed_Tool_Lists()
    {
        Assert.Contains("at most 128 functions", ChatError(Tools("{}")).Message);                       // not a list
        Assert.Contains("Each tool must have type function", ChatError(Tools("[123]")).Message);          // item not an object
        Assert.Contains("Each tool must have type function", ChatError(Tools("""[{"function":{"name":"f"}}]""")).Message);   // missing type
        Assert.Contains("Each tool must have type function", ChatError(Tools("""[{"type":"bogus","function":{"name":"f"}}]""")).Message);
        Assert.Contains("Each tool must have type function", ChatError(Tools("""[{"type":"function","function":{"name":"f"},"extra":1}]""")).Message);
        Assert.Contains("name, description, parameters, and strict only", ChatError(Tools("""[{"type":"function","function":{"name":"f","bogus":1}}]""")).Message);
    }

    [Fact]
    public void Chat_Rejects_Bad_Name_Description_And_Strict()
    {
        Assert.Contains("Function names must use", ChatError(Tools("""[{"type":"function","function":{"name":"bad name"}}]""")).Message);
        Assert.Contains("Function names must use", ChatError(Tools("""[{"type":"function","function":{}}]""")).Message);          // missing name
        Assert.Contains("must be unique", ChatError(Tools("""[{"type":"function","function":{"name":"f"}},{"type":"function","function":{"name":"f"}}]""")).Message);
        Assert.Contains("description must be text", ChatError(Tools("""[{"type":"function","function":{"name":"f","description":123}}]""")).Message);
        Assert.Contains("strict flag must be true or false", ChatError(Tools("""[{"type":"function","function":{"name":"f","strict":"yes"}}]""")).Message);
    }

    [Fact]
    public void Chat_Rejects_Bad_Parameters_And_Properties()
    {
        Assert.Contains("must describe a JSON object", ChatError(Tools("""[{"type":"function","function":{"name":"f","parameters":"x"}}]""")).Message);
        Assert.Contains("must describe a JSON object", ChatError(Tools("""[{"type":"function","function":{"name":"f","parameters":{"type":"string"}}}]""")).Message);
        Assert.Contains("properties must be an object", ChatError(Tools("""[{"type":"function","function":{"name":"f","parameters":{"properties":[]}}}]""")).Message);
        Assert.Contains("fit a template tag", ChatError(Tools("""[{"type":"function","function":{"name":"f","parameters":{"properties":{"a<b":{}}}}}]""")).Message);
        Assert.Contains("fit a template tag", ChatError(Tools("""[{"type":"function","function":{"name":"f","parameters":{"properties":{"a":123}}}}]""")).Message);
    }

    [Fact]
    public void Chat_Rejects_Invalid_Schema_Via_Check()
    {
        // A property whose declared type is unknown fails check_schema and is remapped to the size/limit message.
        var error = ChatError(Tools("""[{"type":"function","function":{"name":"f","parameters":{"properties":{"a":{"type":"wrong"}}}}}]"""));
        Assert.Equal("The tool schema is invalid or exceeds its size, depth, reference, or work limit.", error.Message);
        Assert.Equal("tools", error.Param);
    }

    [Fact]
    public void Tool_Choice_Strings_And_Named_Functions()
    {
        const string F = """[{"type":"function","function":{"name":"f"}}]""";
        Assert.Equal("none", Chat(Tools(F, "\"tool_choice\":\"none\"")).ToolChoice);
        Assert.Equal("required", Chat(Tools(F, "\"tool_choice\":\"required\"")).ToolChoice);

        var named = Chat(Tools(F, "\"tool_choice\":{\"type\":\"function\",\"function\":{\"name\":\"f\"}}"));
        var choice = (Dictionary<string, object?>)named.ToolChoice!;
        Assert.Equal("function", choice["type"]);
        Assert.Equal("f", ((Dictionary<string, object?>)choice["function"]!)["name"]);

        Assert.Contains("needs at least one tool", ChatError("""{"messages":[{"role":"user","content":"hi"}],"tool_choice":"required"}""").Message);
        Assert.Contains("advertised function", ChatError(Tools(F, "\"tool_choice\":{\"type\":\"function\",\"function\":{\"name\":\"g\"}}")).Message);
        Assert.Contains("advertised function", ChatError(Tools(F, "\"tool_choice\":{\"type\":\"bogus\"}")).Message);
    }

    [Fact]
    public void Parallel_Tool_Calls_Flag()
    {
        const string F = """[{"type":"function","function":{"name":"f"}}]""";
        Assert.True(Chat(Tools(F)).ParallelToolCalls);
        Assert.False(Chat(Tools(F, "\"parallel_tool_calls\":false")).ParallelToolCalls);
        Assert.Contains("parallel_tool_calls must be true or false",
            ChatError(Tools(F, "\"parallel_tool_calls\":\"yes\"")).Message);
    }

    [Fact]
    public void Shared_Budget_Rejects_Many_Large_Tools()
    {
        // Five functions each carrying a 1000-property schema: individually plausible, together over the shared budget.
        var tools = Enumerable.Range(0, 5).Select(i => (object?)new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?> { ["name"] = "f" + i, ["parameters"] = IntSchema(1000) },
        }).ToList();
        Assert.Throws<ApiError>(() => ToolRequests.ValidateTools(tools));
    }

    private static Dictionary<string, object?> IntSchema(int count)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++) props["p" + i] = new Dictionary<string, object?> { ["type"] = "integer" };
        return new Dictionary<string, object?> { ["type"] = "object", ["properties"] = props };
    }
}