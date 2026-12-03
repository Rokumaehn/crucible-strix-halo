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
    public void Completion_Prompt_Encodes_And_Ids_Pass_Through()
    {
        var text = RequestValidator.ValidateCompletion(JsonDocument.Parse("""{"prompt":"Hello"}""").RootElement, "qwen");
        Assert.Equal(_tokenizer.EncodePrompt("Hello"), _tokenizer.Encode(text));

        var ids = RequestValidator.ValidateCompletion(JsonDocument.Parse("""{"prompt":[1,2,3]}""").RootElement, "qwen");
        Assert.Equal([1, 2, 3], _tokenizer.Encode(ids));
    }

    public void Dispose() => _tokenizer.Dispose();
}
