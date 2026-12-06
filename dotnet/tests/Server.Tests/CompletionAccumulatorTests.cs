using System.Text.Json;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

public class CompletionAccumulatorTests : IDisposable
{
    private readonly ModelTokenizer _tokenizer;

    public CompletionAccumulatorTests() => _tokenizer = new ModelTokenizer(TokenizerPath(), TemplatePath());

    private static string TokenizerPath() =>
        Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json";

    private static string TemplatePath() =>
        Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja";

    private static Request Chat(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateChat(doc.RootElement, "qwen");
    }

    private static JsonElement Done(string reason) =>
        JsonDocument.Parse($$"""{"event":"done","finish_reason":"{{reason}}"}""").RootElement.Clone();

    [Fact]
    public void Client_Stop_String_Truncates_And_Reason_Is_Stop()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"stop":["###"]}""");
        var accumulator = new CompletionAccumulator(_tokenizer, request, promptCount: 0);
        foreach (var id in _tokenizer.EncodePrompt("Hello ### world")) accumulator.OnToken(id);
        var result = accumulator.OnDone(Done("length"));

        Assert.Equal("Hello ", result.Content);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public void No_Stop_Keeps_Full_Text_And_Engine_Reason()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}]}""");
        var accumulator = new CompletionAccumulator(_tokenizer, request, promptCount: 0);
        foreach (var id in _tokenizer.EncodePrompt("Hello world")) accumulator.OnToken(id);
        var result = accumulator.OnDone(Done("length"));

        Assert.Equal("Hello world", result.Content);
        Assert.Equal("length", result.FinishReason);
    }

    [Fact]
    public void End_Of_Turn_Id_Is_Not_Decoded()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}]}""");
        var accumulator = new CompletionAccumulator(_tokenizer, request, promptCount: 0);
        // A stop id decodes to nothing and emits nothing (the request is not streaming).
        Assert.Null(accumulator.OnToken(QwenIds.ImEnd));
        var result = accumulator.OnDone(Done("stop"));

        Assert.Equal("", result.Content);
        Assert.Equal([QwenIds.ImEnd], result.Ids);
    }

    public void Dispose() => _tokenizer.Dispose();
}
