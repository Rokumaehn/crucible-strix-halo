using System.Text.Json;
using Server.Http;
using Server.Model;
using Xunit;

namespace Server.Tests;

public class EnginePayloadTests
{
    private static Request Chat(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateChat(doc.RootElement, "qwen");
    }

    [Fact]
    public void Core_Fields_And_Lookup()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""");
        var payload = EnginePayload.Build(request, [1, 2, 3], context: 32, stopIds: QwenIds.StopIds);

        Assert.Equal(5, (int)payload["max_tokens"]!);
        Assert.Equal(7, (int)payload["spec"]!);
        Assert.Equal("auto", (string)payload["cache_control"]!);
        Assert.Equal(0, (int)payload["cache_prefix_tokens"]!);
        Assert.Equal(QwenIds.StopIds, (int[])payload["stop_ids"]!);
        Assert.True(payload.ContainsKey("temperature"));
        Assert.True(payload.ContainsKey("seed"));
        Assert.Equal(EnginePayload.LookupDepth, (int)payload["lookup"]!); // spec>0 and max>1
        Assert.Equal(EnginePayload.LookupMin, (int)payload["lookup_min"]!);
    }

    [Fact]
    public void No_Lookup_When_Spec_Zero()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5,"spec":0}""");
        var payload = EnginePayload.Build(request, [1, 2, 3], context: 32, stopIds: QwenIds.StopIds);
        Assert.False(payload.ContainsKey("lookup"));
    }

    [Fact]
    public void Context_Overflow_Is_Rejected()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""");
        var error = Assert.Throws<ApiError>(() => EnginePayload.Build(request, [1, 2, 3], context: 5, stopIds: QwenIds.StopIds));
        Assert.Equal("context_length", error.Code);
    }

    [Fact]
    public void Empty_Prompt_Is_Rejected()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""");
        Assert.Throws<ApiError>(() => EnginePayload.Build(request, [], context: 32, stopIds: QwenIds.StopIds));
    }
}
