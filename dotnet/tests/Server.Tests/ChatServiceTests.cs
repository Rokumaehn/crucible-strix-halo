using System.Text;
using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Drives ChatService end-to-end against server/tests/fake_engine.py (no GPU): the OpenAI body shape,
// the SSE frame sequence, include_usage, the text-completion path, and mid-stream error mapping.
[Collection("engine-sequential")]
public class ChatServiceTests
{
    private static readonly string[] FakeVars =
    [
        "FAKE_ENGINE_MODE", "FAKE_CONTEXT", "FAKE_DELAY", "FAKE_REQUEST_LOG", "FAKE_PIXEL_LOG",
        "FAKE_CHANGE_TOKEN", "FAKE_REJECT_TOKEN", "FAKE_REJECT_TEXT", "FAKE_LINE_LIMIT",
        "FAKE_NO_LINE_BYTES", "FAKE_NO_CACHE_TAIL", "FAKE_ABLATE_REQUEST",
    ];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !(dir.Name == "dotnet" && Directory.Exists(Path.Combine(dir.Parent!.FullName, "server"))))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.Parent!.FullName;
    }

    private static string PythonPath => Path.Combine(RepoRoot(), ".venv", "Scripts", "python.exe");
    private static string FakeEnginePath => Path.Combine(RepoRoot(), "server", "tests", "fake_engine.py");
    private static string TokenizerPath => Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json";
    private static string TemplatePath => Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja";

    private sealed class Harness : IDisposable
    {
        private readonly SerialEngineBackend _backend;
        public Harness(SerialEngineBackend backend, ModelTokenizer tokenizer, ChatService service)
        {
            _backend = backend;
            Tokenizer = tokenizer;
            Service = service;
        }
        public ChatService Service { get; }
        public ModelTokenizer Tokenizer { get; }
        public void Dispose() { _backend.Dispose(); Tokenizer.Dispose(); }
    }

    private static Harness Build(Dictionary<string, string?>? vars = null)
    {
        foreach (var name in FakeVars) Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", "256");
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");
        foreach (var (name, value) in vars ?? []) Environment.SetEnvironmentVariable(name, value);

        var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: 256);
        var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        var driver = new GenerationDriver(backend, tokenizer);
        return new Harness(backend, tokenizer, new ChatService(tokenizer, driver, "qwen"));
    }

    private static Request Chat(string json) => RequestValidator.ValidateChat(JsonDocument.Parse(json).RootElement, "qwen");
    private static Request Completion(string json) => RequestValidator.ValidateCompletion(JsonDocument.Parse(json).RootElement, "qwen");
    private static JsonDocument RoundTrip(Dictionary<string, object?> body) => JsonDocument.Parse(JsonSerializer.Serialize(body));

    [Fact]
    public async Task NonStream_Chat_Body_Shape()
    {
        using var h = Build();
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5,"return_token_ids":true}""");
        var ids = h.Service.Prepare(request);
        var body = RoundTrip(await h.Service.CompleteAsync(request, ids));

        Assert.Equal("chat.completion", body.RootElement.GetProperty("object").GetString());
        Assert.Equal("qwen", body.RootElement.GetProperty("model").GetString());
        Assert.StartsWith("chatcmpl-", body.RootElement.GetProperty("id").GetString());

        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("assistant", choice.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("length", choice.GetProperty("finish_reason").GetString());

        var tokenIds = choice.GetProperty("token_ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Assert.Equal(choice.GetProperty("message").GetProperty("content").GetString(), h.Tokenizer.Tokenizer.Decode(tokenIds));

        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(ids.Length, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(5, usage.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(ids.Length + 5, usage.GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public async Task Stream_Chat_Frames_Match_NonStream_Content()
    {
        using var h = Build();
        var json = """{"messages":[{"role":"user","content":"hi"}],"max_tokens":4,"stream":true}""";

        var plain = Chat(json);
        var nonStream = RoundTrip(await h.Service.CompleteAsync(plain, h.Service.Prepare(plain)));
        var expected = nonStream.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!;

        var request = Chat(json);
        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(request, h.Service.Prepare(request)))
            frames.Add(frame);

        Assert.Equal("data: [DONE]\n\n", frames[^1]);
        var chunks = frames[..^1].Select(f => JsonDocument.Parse(f["data: ".Length..^2])).ToArray();

        Assert.All(chunks, c => Assert.Equal("chat.completion.chunk", c.RootElement.GetProperty("object").GetString()));
        var startDelta = chunks[0].RootElement.GetProperty("choices")[0].GetProperty("delta");
        Assert.Equal("assistant", startDelta.GetProperty("role").GetString());

        Assert.Contains(chunks, c => c.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString() == "length");
        Assert.DoesNotContain(chunks, c => c.RootElement.TryGetProperty("usage", out var u) && u.ValueKind != JsonValueKind.Null);

        var content = new StringBuilder();
        foreach (var chunk in chunks)
        {
            var delta = chunk.RootElement.GetProperty("choices")[0].GetProperty("delta");
            if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                content.Append(c.GetString());
        }
        Assert.Equal(expected, content.ToString());
    }

    [Fact]
    public async Task Stream_Include_Usage_Emits_Usage_Frame()
    {
        using var h = Build();
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":3,"stream":true,"stream_options":{"include_usage":true}}""");
        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(request, h.Service.Prepare(request)))
            frames.Add(frame);

        var chunks = frames[..^1].Select(f => JsonDocument.Parse(f["data: ".Length..^2])).ToArray();
        var usageChunk = Assert.Single(chunks, c =>
            c.RootElement.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object);
        Assert.Equal(3, usageChunk.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
        Assert.Empty(usageChunk.RootElement.GetProperty("choices").EnumerateArray());
    }

    [Fact]
    public async Task NonStream_Completion_Text_Shape()
    {
        using var h = Build();
        var request = Completion("""{"prompt":"hi","max_tokens":4}""");
        var body = RoundTrip(await h.Service.CompleteAsync(request, h.Service.Prepare(request)));

        Assert.Equal("text_completion", body.RootElement.GetProperty("object").GetString());
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.True(choice.TryGetProperty("text", out _));
        Assert.False(choice.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Stream_Engine_Error_Maps_To_ApiError()
    {
        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5,"stream":true}""");
        int lastPromptId;
        using (var probe = new ModelTokenizer(TokenizerPath, TemplatePath))
            lastPromptId = probe.Encode(request)[^1]; // the fake rejects when the last prompt id matches

        using var h = Build(new() { ["FAKE_REJECT_TOKEN"] = lastPromptId.ToString() });
        var ids = h.Service.Prepare(request);

        var error = await Assert.ThrowsAsync<ApiError>(async () =>
        {
            await foreach (var _ in h.Service.StreamFramesAsync(request, ids)) { }
        });
        Assert.Equal(EngineMessages.EngineRejected, error.Message);
    }
}
