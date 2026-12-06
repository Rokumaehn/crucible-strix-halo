using System.Text.Json;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Validates ModelTokenizer: the chat prompt it renders must match the jinja2 oracle byte-for-byte for
// the matching scenario context, and the prompt it encodes must round-trip through decode.
public class ModelTokenizerTests : IDisposable
{
    private readonly ModelTokenizer _tokenizer;

    public ModelTokenizerTests() =>
        _tokenizer = new ModelTokenizer(TokenizerPath(), TemplatePath());

    private static string ParityDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !(dir.Name == "dotnet" && Directory.Exists(Path.Combine(dir.FullName, "tools", "parity"))))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "tools", "parity");
    }

    private static string TokenizerPath() =>
        Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json";

    private static string TemplatePath() =>
        Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja";

    private static string GoldenOut(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ParityDir(), "py_jinja.json")));
        foreach (var entry in doc.RootElement.EnumerateArray())
            if (entry.GetProperty("name").GetString() == name)
                return entry.GetProperty("out").GetString()!;
        throw new InvalidOperationException($"no golden scenario {name}");
    }

    private static Request Chat(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateChat(doc.RootElement, "qwen");
    }

    // The tool-prompt goldens come from template_oracle.py, which renders each scenario body through the real
    // server.api.validate_request and server.template.ChatTemplate rather than feeding a Jinja context directly.
    private static string ParityFile(string name) => Path.Combine(ParityDir(), name);

    private static JsonElement ScenarioBody(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ParityFile("template_scenarios.json")));
        foreach (var scenario in doc.RootElement.EnumerateArray())
            if (scenario.GetProperty("name").GetString() == name)
                return scenario.GetProperty("body").Clone();
        throw new InvalidOperationException($"no template scenario {name}");
    }

    private static string TemplateGolden(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ParityFile("py_template.json")));
        foreach (var entry in doc.RootElement.EnumerateArray())
            if (entry.GetProperty("name").GetString() == name)
                return entry.GetProperty("out").GetString()!;
        throw new InvalidOperationException($"no template golden scenario {name}");
    }

    [Theory]
    [InlineData("tools_auto")]
    [InlineData("tools_none")]
    [InlineData("tools_required")]
    [InlineData("tools_named")]
    [InlineData("tools_system_required")]
    [InlineData("tools_strict")]
    [InlineData("tools_unicode")]
    [InlineData("tools_schema_kinds")]
    [InlineData("tools_two_and_default_parameters")]
    [InlineData("tools_with_thinking")]
    [InlineData("history_tool_round_trip")]
    [InlineData("history_cut_arguments")]
    [InlineData("history_reasoning_alias")]
    [InlineData("history_content_parts")]
    public void Rendered_Chat_Prompt_Matches_Oracle(string name)
    {
        var request = RequestValidator.ValidateChat(ScenarioBody(name), "qwen");
        Assert.Equal(TemplateGolden(name), _tokenizer.RenderChat(request));
    }

    [Fact]
    public void An_Empty_Tool_List_Renders_What_A_Request_Without_Them_Renders()
    {
        var withTools = Chat("""{"max_tokens":128,"enable_thinking":false,"messages":[{"role":"user","content":"Hi"}],"tools":[]}""");
        var without = Chat("""{"max_tokens":128,"enable_thinking":false,"messages":[{"role":"user","content":"Hi"}]}""");
        Assert.Empty(withTools.Tools);
        Assert.Equal(_tokenizer.RenderChat(without), _tokenizer.RenderChat(withTools));
    }

    [Fact]
    public void A_Required_Choice_Extends_The_Leading_System_Message()
    {
        var request = Chat("""
            {"max_tokens":128,"enable_thinking":false,"tool_choice":"required",
             "messages":[{"role":"system","content":"You are helpful."},{"role":"user","content":"Hi"}],
             "tools":[{"type":"function","function":{"name":"ping","description":"Ping"}}]}
            """);
        var prompt = _tokenizer.RenderChat(request);
        Assert.Contains("You are helpful.\n\nCall one of the available tools. Do not give a text-only answer.", prompt);
        Assert.Contains("# Tools", prompt);
    }

    [Fact]
    public void A_Named_Choice_Adds_A_System_Message_When_There_Is_None()
    {
        var request = Chat("""
            {"max_tokens":128,"enable_thinking":false,"tool_choice":{"type":"function","function":{"name":"ping"}},
             "messages":[{"role":"user","content":"Hi"}],
             "tools":[{"type":"function","function":{"name":"ping","description":"Ping"}}]}
            """);
        Assert.Contains("Call the function ping. Do not call another function.", _tokenizer.RenderChat(request));
    }

    [Fact]
    public void A_Forbidden_Choice_Renders_No_Tools_Block()
    {
        var request = Chat("""
            {"max_tokens":128,"enable_thinking":false,"tool_choice":"none",
             "messages":[{"role":"user","content":"Hi"}],
             "tools":[{"type":"function","function":{"name":"ping","description":"Ping"}}]}
            """);
        var prompt = _tokenizer.RenderChat(request);
        Assert.DoesNotContain("# Tools", prompt);
        Assert.DoesNotContain("ping", prompt);
    }

    [Fact]
    public void Default_Chat_Matches_Oracle_Enable_Thinking_False()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"Hello"}]}""");
        Assert.False(request.EnableThinking);
        Assert.Equal(GoldenOut("enable_thinking_false"), _tokenizer.RenderChat(request));
    }

    [Fact]
    public void Effort_Low_Matches_Oracle()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"Hello"}],"reasoning_effort":"low"}""");
        Assert.True(request.EnableThinking);
        Assert.Equal("low", request.ReasoningEffort);
        Assert.Equal(GoldenOut("effort_low"), _tokenizer.RenderChat(request));
    }

    [Fact]
    public void Chat_Prompt_Encode_RoundTrips()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"Hello"}]}""");
        var rendered = _tokenizer.RenderChat(request);
        var ids = _tokenizer.Encode(request);
        Assert.NotEmpty(ids);
        Assert.Equal(rendered, _tokenizer.Tokenizer.Decode(ids));
    }

    [Fact]
    public void Think_Close_IDs_Wrap_The_Budget_Sentence_And_End_Tag()
    {
        var ids = _tokenizer.ThinkCloseIds();
        var text = _tokenizer.Tokenizer.Decode(ids);
        Assert.StartsWith("\n\n" + Thinking.ThinkBudget.QwenBudgetSentence + "\n", text);
        Assert.EndsWith("\n\n", text);
        Assert.Contains(Thinking.ThinkBudget.ThinkEnd, text);
        Assert.Single(ids, id => id == _tokenizer.ThinkEndId);
        Assert.Same(ids, _tokenizer.ThinkCloseIds()); // tokenized once, then cached
    }

    [Fact]
    public void Completion_Prompt_Encodes_And_Ids_Pass_Through()
    {
        var text = RequestValidator.ValidateCompletion(JsonDocument.Parse("""{"prompt":"Hello"}""").RootElement, "qwen");
        Assert.Equal(_tokenizer.EncodePrompt("Hello"), _tokenizer.Encode(text));

        var ids = RequestValidator.ValidateCompletion(JsonDocument.Parse("""{"prompt":[1,2,3]}""").RootElement, "qwen");
        Assert.Equal([1, 2, 3], _tokenizer.Encode(ids));
    }

    public void Dispose() => _tokenizer.Dispose();
}
