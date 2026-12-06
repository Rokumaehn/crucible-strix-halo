using System.Text;
using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Drives ChatService end-to-end against server/tests/fake_engine.py with scripted token ids (no GPU):
// the thinking split's message fields, SSE deltas, the length cut inside reasoning, thinking off, and
// the min-thinking skip rule. Mirrors server/tests/test_thinking.py ThinkingHttpTest and
// server/tests/test_min_thinking.py boundary cases.
[Collection("engine-sequential")]
public class ThinkingHttpTests
{
    private const int Context = 2048;
    private const int ThinkEndId = 248069; // </think>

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

    // One harness per test: the fake engine reads its script from the environment at startup.
    // minThinkingTokens mirrors the Python Service default (0: the rule off); the shipped serve flag
    // passes 256, which the skip-rule tests set explicitly. thinkingAnswerRoom 0 turns the think-cap close
    // rule off, mirroring the Python stub tokenizer that lacks think_close_ids (so think_cap is None there);
    // the split tests use it to exercise reasoning/answer separation without the cap firing.
    private static Harness Build(string tokensCsv, string finish = "length", int minThinkingTokens = 0,
        int? thinkingAnswerRoom = null)
    {
        FakeEngineEnv.Clear();
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", Context.ToString());
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");
        Environment.SetEnvironmentVariable("FAKE_TOKENS", tokensCsv);
        Environment.SetEnvironmentVariable("FAKE_FINISH", finish);

        var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: Context);
        var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        var driver = new GenerationDriver(backend, tokenizer);
        return new Harness(backend, tokenizer,
            new ChatService(tokenizer, driver, "qwen", minThinkingTokens: minThinkingTokens, thinkingAnswerRoom: thinkingAnswerRoom));
    }

    // A script of text pieces and raw ids: strings encode through the tokenizer, ints pass through
    // (the end tag arrives as its own token, as the model writes it).
    private static string Script(ModelTokenizer tokenizer, params object[] pieces)
    {
        var ids = new List<int>();
        foreach (var piece in pieces)
        {
            if (piece is int id) ids.Add(id);
            else ids.AddRange(tokenizer.EncodePrompt((string)piece));
        }
        return string.Join(",", ids);
    }

    private static Request Chat(string json) => RequestValidator.ValidateChat(JsonDocument.Parse(json).RootElement, "qwen");
    private static JsonDocument RoundTrip(Dictionary<string, object?> body) => JsonDocument.Parse(JsonSerializer.Serialize(body));

    private static string JoinedReasoning(JsonElement[] chunks)
    {
        var text = new StringBuilder();
        foreach (var delta in Deltas(chunks))
            if (delta.TryGetProperty("reasoning_content", out var r) && r.ValueKind == JsonValueKind.String)
                text.Append(r.GetString());
        return text.ToString();
    }

    private static string JoinedContent(JsonElement[] chunks)
    {
        var text = new StringBuilder();
        foreach (var delta in Deltas(chunks))
            if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                text.Append(c.GetString());
        return text.ToString();
    }

    // The deltas of the choice-bearing chunks (the usage-only chunk has no choices).
    private static IEnumerable<JsonElement> Deltas(JsonElement[] chunks)
    {
        foreach (var chunk in chunks)
        {
            var choices = chunk.GetProperty("choices");
            if (choices.GetArrayLength() == 0) continue;
            yield return choices[0].GetProperty("delta");
        }
    }

    private static JsonElement[] DataChunks(List<string> frames) =>
        [.. frames[..^1].Select(f => JsonDocument.Parse(f["data: ".Length..^2]).RootElement)];

    // The standard thought: reasoning pieces, the end tag as its own token, then the answer pieces.
    private const string ReasonText = "\nThe user wants 17+25 = 42.\n";
    private const string AnswerText = "\n\nThe sum is 42.";

    private static string ThoughtScript(ModelTokenizer tokenizer)
    {
        var reason = tokenizer.EncodePrompt("\nThe user").Concat(tokenizer.EncodePrompt(" wants 17+25"))
            .Concat(tokenizer.EncodePrompt(" = 42.\n")).ToArray();
        var answer = tokenizer.EncodePrompt(AnswerText);
        Assert.Equal(ReasonText + AnswerText, tokenizer.Tokenizer.Decode([.. reason, .. answer]));
        return string.Join(",", reason.Concat([ThinkEndId]).Concat(answer));
    }

    private static int ThoughtReasonTokens(ModelTokenizer tokenizer) =>
        tokenizer.EncodePrompt("\nThe user").Length + tokenizer.EncodePrompt(" wants 17+25").Length +
        tokenizer.EncodePrompt(" = 42.\n").Length + 1; // the end-tag token counts too

    [Fact]
    public async Task NonStream_Message_Carries_Reasoning_Content()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(ThoughtScript(probe), thinkingAnswerRoom: 0);
        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":32}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var choice = body.RootElement.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        Assert.Equal("The sum is 42.", message.GetProperty("content").GetString());
        Assert.Equal("The user wants 17+25 = 42.", message.GetProperty("reasoning_content").GetString());

        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(ThoughtReasonTokens(probe), usage.GetProperty("completion_tokens_details").GetProperty("reasoning_tokens").GetInt32());
        Assert.Equal(ThoughtScript(probe).Split(',').Length, usage.GetProperty("completion_tokens").GetInt32());
    }

    [Fact]
    public async Task Stream_Deltas_Split_Reasoning_From_Content()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(ThoughtScript(probe), thinkingAnswerRoom: 0);
        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":32,"stream":true,"stream_options":{"include_usage":true}}"""));

        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(plan.Request, plan.Ids))
            frames.Add(frame);

        var chunks = DataChunks(frames);
        Assert.Equal("The user wants 17+25 = 42.\n", JoinedReasoning(chunks));
        Assert.Equal("The sum is 42.", JoinedContent(chunks));
        Assert.DoesNotContain("</think>", JoinedReasoning(chunks) + JoinedContent(chunks));
        var usageChunk = Assert.Single(chunks, c => c.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object);
        Assert.Equal(ThoughtReasonTokens(probe),
            usageChunk.GetProperty("usage").GetProperty("completion_tokens_details").GetProperty("reasoning_tokens").GetInt32());
    }

    [Fact]
    public async Task Length_Cut_Inside_Reasoning_Releases_Held_Text()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var script = Script(probe, "Still", " thinking", " </th");
        using var h = Build(script, finish: "length", thinkingAnswerRoom: 0);
        var json = """{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":32}""";

        var plan = h.Service.Prepare(Chat(json));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("length", choice.GetProperty("finish_reason").GetString());
        Assert.Equal("Still thinking </th", choice.GetProperty("message").GetProperty("reasoning_content").GetString());
        Assert.Equal("", choice.GetProperty("message").GetProperty("content").GetString());
        // Every scripted token lands in the open reasoning block (the cut never reaches an end tag).
        Assert.Equal(script.Split(',').Length,
            body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details").GetProperty("reasoning_tokens").GetInt32());

        var streamPlan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":32,"stream":true}"""));
        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(streamPlan.Request, streamPlan.Ids))
            frames.Add(frame);
        var chunks = DataChunks(frames);
        Assert.Equal("Still thinking </th", JoinedReasoning(chunks));
        Assert.Equal("", JoinedContent(chunks));
        Assert.Equal("length", chunks[^1].GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task Thinking_Off_Keeps_Text_And_No_Details()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, "Plain", " </think> text"));
        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"max_tokens":32}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var message = body.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.Equal("Plain </think> text", message.GetProperty("content").GetString());
        Assert.False(message.TryGetProperty("reasoning_content", out _));
        Assert.False(body.RootElement.GetProperty("usage").TryGetProperty("completion_tokens_details", out _));
    }

    [Fact]
    public async Task Small_Answer_Room_Serves_Thinking_Off_With_Skip_Marker()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, "Fine."), minThinkingTokens: 256);

        // max_tokens 1100 leaves a 1024-token room: the close limit 76 is below --min-thinking-tokens 256.
        var on = Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":1100}""");
        var plan = h.Service.Prepare(on);
        Assert.False(plan.Request.EnableThinking);
        Assert.Equal("min_thinking_tokens", plan.Request.ThinkingSkippedBy);
        // The skip re-renders: the off prompt is another length than the thinking-on prompt.
        Assert.NotEqual(h.Tokenizer.RenderChat(on), h.Tokenizer.RenderChat(plan.Request));

        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));
        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal("min_thinking_tokens", usage.GetProperty("completion_tokens_details").GetProperty("reasoning_skipped_by").GetString());
        Assert.False(body.RootElement.GetProperty("choices")[0].GetProperty("message").TryGetProperty("reasoning_content", out _));
    }

    [Theory]
    [InlineData(1280)] // the close limit is exactly 256: no skip
    [InlineData(1100)] // with an explicit budget the user's intent wins: no skip
    public async Task Skip_Rule_Boundaries(int maxTokens)
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, "Fine."), minThinkingTokens: 256);

        var budget = maxTokens == 1100
            ? """{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":1100,"max_thinking_tokens":50}"""
            : $$"""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":{{maxTokens}}}""";
        var plan = h.Service.Prepare(Chat(budget));
        Assert.True(plan.Request.EnableThinking);
        Assert.Null(plan.Request.ThinkingSkippedBy);
    }

    [Fact]
    public async Task Min_Thinking_Zero_Turns_The_Rule_Off()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, "Fine."), minThinkingTokens: 0);
        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":1100}"""));
        Assert.True(plan.Request.EnableThinking);
        Assert.Null(plan.Request.ThinkingSkippedBy);
    }
}