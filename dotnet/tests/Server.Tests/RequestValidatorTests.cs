using System.Text.Json;
using Server.Model;
using Xunit;

namespace Server.Tests;

public class RequestValidatorTests
{
    private const string Model = "qwen";

    private static Request Chat(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateChat(doc.RootElement, Model);
    }

    private static Request Completion(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateCompletion(doc.RootElement, Model);
    }

    private static ApiError ChatError(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Assert.Throws<ApiError>(() => RequestValidator.ValidateChat(doc.RootElement, Model));
    }

    private const string User = """{"messages":[{"role":"user","content":"hi"}]}""";

    [Fact]
    public void Chat_Minimal_Defaults()
    {
        var r = Chat(User);
        Assert.Equal("chat", r.Kind);
        Assert.Equal(Model, r.Model);
        Assert.Equal(128, r.MaxTokens);
        Assert.False(r.MaxTokensAll);
        Assert.Equal(0, r.Temperature);
        Assert.Equal(7, r.Spec);
        Assert.False(r.Stream);
        Assert.False(r.IncludeUsage);
        Assert.False(r.EnableThinking);
        Assert.Equal("xhigh", r.ReasoningEffort);
        Assert.Null(r.PreserveThinking);
        Assert.Single(r.Messages);
    }

    [Fact]
    public void Unknown_Field_Is_Rejected()
    {
        var error = ChatError("""{"messages":[{"role":"user","content":"hi"}],"foo":1}""");
        Assert.Equal("foo is not supported. Use temperature, top_k, top_p, min_p, and seed for sampling.", error.Message);
        Assert.Equal("foo", error.Param);
    }

    [Fact]
    public void Empty_Tools_Are_Accepted()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"tools":[]}""");
        Assert.Empty(r.Tools);
        Assert.Equal("auto", r.ToolChoice);
        Assert.True(r.ParallelToolCalls);
    }

    [Fact]
    public void Model_Mismatch_Is_404()
    {
        var error = ChatError("""{"model":"other","messages":[{"role":"user","content":"hi"}]}""");
        Assert.Equal(404, error.Status);
        Assert.Equal("The loaded model is qwen.", error.Message);
    }

    [Fact]
    public void Both_Count_Fields_Rejected()
    {
        Assert.Contains("not both", ChatError("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5,"max_completion_tokens":5}""").Message);
    }

    [Fact]
    public void Count_Range()
    {
        Assert.Equal(5, Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""").MaxTokens);
        Assert.Contains("max_tokens must be an integer in [1,262144]", ChatError("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":0}""").Message);
        Assert.Throws<ApiError>(() => Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":262145}"""));
    }

    [Fact]
    public void Temperature_Range()
    {
        Assert.Equal(1.5, Chat("""{"messages":[{"role":"user","content":"hi"}],"temperature":1.5}""").Temperature);
        Assert.Throws<ApiError>(() => Chat("""{"messages":[{"role":"user","content":"hi"}],"temperature":3}"""));
    }

    [Fact]
    public void Reasoning_Effort_Low_Turns_Thinking_On()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"reasoning_effort":"low"}""");
        Assert.True(r.EnableThinking);
        Assert.Equal("low", r.ReasoningEffort);
        Assert.Equal("low", r.EffortWord);
    }

    [Fact]
    public void Reasoning_Effort_None_Turns_Thinking_Off()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"reasoning_effort":"none"}""");
        Assert.False(r.EnableThinking);
        Assert.Equal("xhigh", r.ReasoningEffort);
    }

    [Fact]
    public void Effort_Word_Max_Wins_Over_High()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"reasoning_effort":"high","chat_template_kwargs":{"reasoning_effort":"max"}}""");
        Assert.Equal("max", r.EffortWord);
        Assert.Equal("xhigh", r.ReasoningEffort);
    }

    [Fact]
    public void Enable_Thinking_Disagree_Is_Error()
    {
        var error = ChatError("""{"messages":[{"role":"user","content":"hi"}],"enable_thinking":true,"chat_template_kwargs":{"enable_thinking":false}}""");
        Assert.Contains("disagree", error.Message);
    }

    [Fact]
    public void Preserve_Thinking_From_Kwargs()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"chat_template_kwargs":{"preserve_thinking":true}}""");
        Assert.True(r.PreserveThinking);
    }

    [Fact]
    public void Kwargs_Unknown_Key_Is_Error()
    {
        Assert.Contains("chat_template_kwargs supports", ChatError("""{"messages":[{"role":"user","content":"hi"}],"chat_template_kwargs":{"nope":1}}""").Message);
    }

    [Fact]
    public void Stream_And_Usage()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"stream":true,"stream_options":{"include_usage":true}}""");
        Assert.True(r.Stream);
        Assert.True(r.IncludeUsage);
    }

    [Fact]
    public void Stream_Options_Unknown_Key_Is_Error()
    {
        Assert.Contains("stream_options supports include_usage only", ChatError("""{"messages":[{"role":"user","content":"hi"}],"stream_options":{"nope":true}}""").Message);
    }

    [Fact]
    public void Stop_Is_Parsed()
    {
        var r = Chat("""{"messages":[{"role":"user","content":"hi"}],"stop":["###","END"]}""");
        Assert.Equal(["###", "END"], r.Stop);
    }

    [Fact]
    public void Seed_Explicit()
    {
        Assert.Equal(42UL, Chat("""{"messages":[{"role":"user","content":"hi"}],"seed":42}""").Seed);
    }

    [Fact]
    public void N_Must_Be_One()
    {
        Assert.Throws<ApiError>(() => Chat("""{"messages":[{"role":"user","content":"hi"}],"n":2}"""));
    }

    [Fact]
    public void Chat_With_Prompt_Is_Error()
    {
        Assert.Equal("Use messages for chat requests.", ChatError("""{"prompt":"hi"}""").Message);
    }

    [Fact]
    public void Image_Content_Is_Rejected()
    {
        var error = ChatError("""{"messages":[{"role":"user","content":[{"type":"image","image":"x"}]}]}""");
        Assert.Contains("Only text message content is supported", error.Message);
    }

    [Fact]
    public void Text_Block_Content_Is_Accepted()
    {
        var r = Chat("""{"messages":[{"role":"user","content":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}]}""");
        Assert.Single(r.Messages);
    }

    [Fact]
    public void Completion_Text_And_Ids()
    {
        Assert.Equal("hi", Completion("""{"prompt":"hi"}""").PromptText);
        Assert.Equal([1, 2, 3], Completion("""{"prompt":[1,2,3]}""").PromptIds!);
    }

    [Fact]
    public void Completion_Rejects_Empty_Prompt_And_Messages_And_Tools()
    {
        Assert.Throws<ApiError>(() => Completion("""{"prompt":""}"""));
        Assert.Contains("Use prompt for completion", CompletionError("""{"messages":[{"role":"user","content":"hi"}]}""").Message);
        // Tool fields are known but chat-only, so completion names the policy rather than an unknown field.
        var error = CompletionError("""{"prompt":"hi","tools":[]}""");
        Assert.Equal("Tool fields are supported by chat completions only.", error.Message);
        Assert.Equal("tools", error.Param);
    }

    private static ApiError CompletionError(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Assert.Throws<ApiError>(() => RequestValidator.ValidateCompletion(doc.RootElement, Model));
    }
}
