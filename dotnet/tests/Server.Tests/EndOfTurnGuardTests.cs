using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Drives the end-of-turn guard end-to-end against server/tests/fake_engine.py with scripted token ids
// (no GPU): an end-of-turn token inside the reasoning or an open tool call is written as its plain text
// and the reply goes on in a continuation job (http.py keep_end_of_turn), the calls of the reasoning are
// made at finish (response.py calls_from_reasoning), and the limits, the stop-string cut and the guard
// switch behave as in server/tests/test_end_of_turn_guard.py and test_toolcall_think.py.
[Collection("engine-sequential")]
public class EndOfTurnGuardTests
{
    private const int Context = 4096;
    private const int ThinkEndId = 248069; // </think>
    private const string AnswerText = "\n\nThe sum is 42.";
    private const string AnswerPlain = "The sum is 42.";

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
        public Harness(SerialEngineBackend backend, ModelTokenizer tokenizer, ChatService service, string logPath)
        {
            _backend = backend;
            Tokenizer = tokenizer;
            Service = service;
            LogPath = logPath;
        }
        public ChatService Service { get; }
        public ModelTokenizer Tokenizer { get; }
        public string LogPath { get; }
        public void Dispose()
        {
            _backend.Dispose();
            Tokenizer.Dispose();
            try { File.Delete(LogPath); } catch (IOException) { }
        }
    }

    // One harness per test: the fake engine reads its scripts from the environment at startup. tokensCsv
    // and finishCsv carry one ";"-separated entry per submitted job (the last repeats). minThinkingTokens 0
    // mirrors the Python Service default (skip rule off). context defaults to 4096; tests that ask for a
    // large max_tokens raise it (the think cap counts max_tokens alone, so the cap is unchanged).
    private static Harness Build(string tokensCsv, string finishCsv, bool guard = true, int context = 4096)
    {
        FakeEngineEnv.Clear();
        var logPath = Path.Combine(Path.GetTempPath(), $"crucible_guard_{Guid.NewGuid():N}.jsonl");
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", context.ToString());
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");
        Environment.SetEnvironmentVariable("FAKE_TOKENS", tokensCsv);
        Environment.SetEnvironmentVariable("FAKE_FINISH", finishCsv);
        Environment.SetEnvironmentVariable("FAKE_REQUEST_LOG", logPath);

        var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: context);
        var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        var driver = new GenerationDriver(backend, tokenizer, endOfTurnGuard: guard);
        return new Harness(backend, tokenizer,
            new ChatService(tokenizer, driver, "qwen", minThinkingTokens: 0), logPath);
    }

    // The payloads the engine received, in submission order (FAKE_REQUEST_LOG).
    private static List<(int[] Ids, int MaxTokens)> Submissions(Harness h)
    {
        var result = new List<(int[], int)>();
        foreach (var line in File.ReadAllLines(h.LogPath))
        {
            if (line.Trim().Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var ids = doc.RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            result.Add((ids, doc.RootElement.GetProperty("max_tokens").GetInt32()));
        }
        return result;
    }

    // Reasoning filler: encode a plain fragment and repeat it to `count` ids. Decoding is additive for ASCII
    // text tokens, so the incremental pipeline and the batch decode agree (the OnDone prefix check holds).
    private static int[] Filler(ModelTokenizer t, int count)
    {
        var frag = t.EncodePrompt("thinking");
        var ids = new List<int>();
        while (ids.Count < count) ids.AddRange(frag);
        return ids.Take(count).ToArray();
    }

    private static string Csv(params int[][] groups) => string.Join(";", groups.Select(g => string.Join(",", g)));

    private static Request Chat(string json) => RequestValidator.ValidateChat(JsonDocument.Parse(json).RootElement, "qwen");
    private static Request Completion(string json) => RequestValidator.ValidateCompletion(JsonDocument.Parse(json).RootElement, "qwen");
    private static JsonDocument RoundTrip(Dictionary<string, object?> body) => JsonDocument.Parse(JsonSerializer.Serialize(body));

    // One function tool, "read", taking a path.
    private const string Tools = """
        [{"type":"function","function":{"name":"read","description":"Read a file","parameters":{"type":"object",
          "properties":{"path":{"type":"string"},"offset":{"type":"integer"}},"required":["path"]}}}]
        """;

    // The checkpoint call form (server/tool_frame.py). Every tag is assembled from its constants or from
    // parts, never written literally: a literal tag in this file would break the tool-call argument parsing
    // of the harness that carries it.
    private static string CallOpen(string name) =>
        ToolFrame.Start + "\n" + "<" + "function=" + name + ">\n" + ToolFrame.ParameterOpen + "path>\n";

    private static string CallClose() =>
        "\n" + ToolFrame.ParameterClose + "\n" + ToolFrame.FunctionClose + "\n" + ToolFrame.End;

    private static string FullCall(string name, string value) => CallOpen(name) + value + CallClose();

    private static string ToolsBody(bool stream = false, string extra = "") =>
        "{\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}],\"max_tokens\":256,\"tools\":" + Tools +
        (stream ? ",\"stream\":true" : "") + extra + "}";

    private static string ThinkingBody(int maxTokens = 2048, bool stream = false) =>
        "{\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}],\"enable_thinking\":true,\"max_tokens\":" +
        maxTokens + (stream ? ",\"stream\":true,\"stream_options\":{\"include_usage\":true}" : "") + "}";

    private static JsonElement[] DataChunks(List<string> frames) =>
        [.. frames[..^1].Select(f => JsonDocument.Parse(f["data: ".Length..^2]).RootElement)];

    private static IEnumerable<JsonElement> Deltas(JsonElement[] chunks)
    {
        foreach (var chunk in chunks)
        {
            var choices = chunk.GetProperty("choices");
            if (choices.GetArrayLength() == 0) continue;
            yield return choices[0].GetProperty("delta");
        }
    }

    private static string JoinedReasoning(JsonElement[] chunks)
    {
        var text = "";
        foreach (var delta in Deltas(chunks))
            if (delta.TryGetProperty("reasoning_content", out var r) && r.ValueKind == JsonValueKind.String)
                text += r.GetString();
        return text;
    }

    [Fact]
    public async Task Reasoning_End_Of_Turn_Is_Kept_As_Text()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var text = probe.EndOfTurnTextIds(QwenIds.ImEnd);
        var reason = Filler(probe, 3);
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv([.. reason, QwenIds.ImEnd], [ThinkEndId, .. answer, QwenIds.ImEnd]), "stop");

        var plan = h.Service.Prepare(Chat(ThinkingBody()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var subs = Submissions(h);
        Assert.Equal(2, subs.Count);
        // The continuation prefills the output with the token's text in place of the token.
        Assert.Equal([.. plan.Ids, .. reason, .. text], subs[1].Ids);
        // The answer room closes the block at output token 1024; the continuation counts its own tokens.
        Assert.Equal(1024 - reason.Length - text.Length, subs[1].MaxTokens);

        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Contains("<|im_end|>", choice.GetProperty("message").GetProperty("reasoning_content").GetString());
        Assert.Equal(AnswerPlain, choice.GetProperty("message").GetProperty("content").GetString());
        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(reason.Length + text.Length + 1 + answer.Length + 1, usage.GetProperty("completion_tokens").GetInt32());
        var details = usage.GetProperty("completion_tokens_details");
        Assert.Equal(1, details.GetProperty("end_of_turn_kept").GetInt32());
    }

    [Fact]
    public async Task Guard_Off_Keeps_The_Old_Reply()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 3);
        using var h = Build(Csv([.. reason, QwenIds.ImEnd]), "stop", guard: false);

        var plan = h.Service.Prepare(Chat(ThinkingBody()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h)); // no continuation: the token ends the reply as before
        var message = body.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.DoesNotContain("<|im_end|>", message.GetProperty("reasoning_content").GetString());
        Assert.Equal("", message.GetProperty("content").GetString());
        Assert.False(body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details")
            .TryGetProperty("end_of_turn_kept", out _));
    }

    [Fact]
    public async Task End_Of_Turn_In_Answer_Ends_Reply()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv([ThinkEndId, .. answer, QwenIds.ImEnd]), "stop");

        var plan = h.Service.Prepare(Chat(ThinkingBody()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h));
        Assert.Equal("stop", body.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        Assert.False(body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details")
            .TryGetProperty("end_of_turn_kept", out _));
    }

    [Fact]
    public async Task Completions_Are_Never_Guarded()
    {
        using var h = Build(Csv([QwenIds.ImEnd]), "stop");
        var plan = h.Service.Prepare(Completion("""{"prompt":"Hi","max_tokens":16}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h));
        Assert.Equal("stop", body.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        var usage = body.RootElement.GetProperty("usage");
        Assert.False(usage.TryGetProperty("completion_tokens_details", out var d) && d.TryGetProperty("end_of_turn_kept", out _));
    }

    [Fact]
    public async Task The_Seventeenth_End_Of_Turn_Ends_The_Reply()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 1);
        var limit = 16; // http.END_OF_TURN_KEPT reasoning
        var groups = Enumerable.Range(0, limit + 1).Select(_ => new[] { reason[0], QwenIds.ImEnd }).ToArray();
        using var h = Build(Csv(groups), "stop", context: 8192); // max_tokens 4096 needs the room

        var plan = h.Service.Prepare(Chat(ThinkingBody(4096)));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Equal(limit + 1, Submissions(h).Count);
        var message = body.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.Equal("", message.GetProperty("content").GetString());
        var reasoning = message.GetProperty("reasoning_content").GetString()!;
        Assert.Equal(limit, reasoning.Split("<|im_end|>").Length - 1);
        var details = body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details");
        Assert.Equal(limit, details.GetProperty("end_of_turn_kept").GetInt32());
        Assert.Equal("stop", body.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task End_Of_Turn_Inside_An_Open_Call_Is_Kept()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var text = probe.EndOfTurnTextIds(QwenIds.ImEnd);
        var open = probe.EncodePrompt(CallOpen("read"));
        var value = probe.EncodePrompt("a");
        var close = probe.EncodePrompt(CallClose());
        using var h = Build(Csv([.. open, .. value, QwenIds.ImEnd], [.. value, .. close, QwenIds.ImEnd]), "stop");

        var plan = h.Service.Prepare(Chat(ToolsBody()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var subs = Submissions(h);
        Assert.Equal(2, subs.Count);
        Assert.Equal([.. plan.Ids, .. open, .. value, .. text], subs[1].Ids);
        // No think cap on a tools reply: the continuation carries the whole room, unbounded.
        Assert.Equal(256 - open.Length - value.Length - text.Length, subs[1].MaxTokens);
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        var arguments = choice.GetProperty("message").GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("arguments").GetString()!;
        using var parsed = JsonDocument.Parse(arguments);
        Assert.Equal("a<|im_end|>a", parsed.RootElement.GetProperty("path").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details")
            .GetProperty("end_of_turn_kept").GetInt32());
    }

    [Fact]
    public async Task End_Of_Turn_After_A_Closed_Call_Ends_Reply()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var call = probe.EncodePrompt(FullCall("read", "a.py"));
        using var h = Build(Csv([.. call, QwenIds.ImEnd]), "stop");

        var plan = h.Service.Prepare(Chat(ToolsBody()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h));
        Assert.Equal("tool_calls", body.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        var usage = body.RootElement.GetProperty("usage");
        Assert.False(usage.TryGetProperty("completion_tokens_details", out var d) && d.TryGetProperty("end_of_turn_kept", out _));
    }

    [Fact]
    public async Task A_Client_Stop_String_In_The_Kept_Text_Ends_Reply()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var text = probe.EndOfTurnTextIds(QwenIds.ImEnd);
        var open = probe.EncodePrompt(CallOpen("read"));
        var value = probe.EncodePrompt("a");
        using var h = Build(Csv([.. open, .. value, QwenIds.ImEnd]), "stop");

        var plan = h.Service.Prepare(Chat(ToolsBody(extra: ",\"stop\":[\"<|im_end|>\"]")));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h)); // the kept text matched the stop string: no second job runs
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(open.Length + value.Length + text.Length, usage.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(1, usage.GetProperty("completion_tokens_details").GetProperty("end_of_turn_kept").GetInt32());
        // The incomplete call went out as content (the stop filter ate the kept text before the parser).
        Assert.True(usage.GetProperty("tool_call_fallback").GetBoolean());
        Assert.StartsWith(ToolFrame.Start, choice.GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task Stream_Shows_The_Kept_Text_And_The_Count()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 3);
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv([.. reason, QwenIds.ImEnd], [ThinkEndId, .. answer, QwenIds.ImEnd]), "stop");

        var plan = h.Service.Prepare(Chat(ThinkingBody(stream: true)));
        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(plan.Request, plan.Ids))
            frames.Add(frame);

        var chunks = DataChunks(frames);
        Assert.Contains("<|im_end|>", JoinedReasoning(chunks));
        var usageChunk = Assert.Single(chunks, c => c.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object);
        Assert.Equal(1, usageChunk.GetProperty("usage").GetProperty("completion_tokens_details")
            .GetProperty("end_of_turn_kept").GetInt32());
    }

    [Fact]
    public async Task Calls_Before_The_End_Of_Turn_In_The_Reasoning_Are_Made()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var script = probe.EncodePrompt("let me read it\n\n" + FullCall("read", "a.py"));
        using var h = Build(Csv([.. script, QwenIds.ImEnd]), "stop", context: 8192); // max_tokens 4096 needs the room

        var plan = h.Service.Prepare(Chat("{\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}],\"enable_thinking\":true,\"max_tokens\":4096,\"tools\":" + Tools + "}"));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h)); // no end-of-turn guard continuation
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        var message = choice.GetProperty("message");
        Assert.Equal(JsonValueKind.Null, message.GetProperty("content").ValueKind);
        var calls = message.GetProperty("tool_calls");
        Assert.Equal(1, calls.GetArrayLength());
        Assert.Equal("read", calls[0].GetProperty("function").GetProperty("name").GetString());
        // The call text stays in the reasoning, where the stream sent it.
        Assert.Contains("<" + "tool_call>", message.GetProperty("reasoning_content").GetString());
        var details = body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details");
        Assert.Equal(1, details.GetProperty("tool_call_from_reasoning").GetInt32());
        Assert.False(details.TryGetProperty("end_of_turn_kept", out _));
    }

    [Fact]
    public async Task More_Reasoning_After_A_Call_Keeps_The_Guard()
    {
        // The turn does not end on the call: prose between two calls is not a call, so the guard acts.
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var text = probe.EndOfTurnTextIds(QwenIds.ImEnd);
        var script = probe.EncodePrompt("r\n\n" + FullCall("read", "a.py") + " hmm " + FullCall("read", "b.py"));
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv([.. script, QwenIds.ImEnd], [ThinkEndId, .. answer, QwenIds.ImEnd]), "stop",
            context: 8192); // max_tokens 4096 needs the room

        var plan = h.Service.Prepare(Chat("{\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}],\"enable_thinking\":true,\"max_tokens\":4096,\"tools\":" + Tools + "}"));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var subs = Submissions(h);
        Assert.Equal(2, subs.Count);
        // The continuation prefills the output with the token's text in place of the token.
        Assert.Equal([.. plan.Ids, .. script, .. text], subs[1].Ids);
        var message = body.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.False(message.TryGetProperty("tool_calls", out _));
        Assert.Equal(AnswerPlain, message.GetProperty("content").GetString());
        Assert.EndsWith("<|im_end|>", message.GetProperty("reasoning_content").GetString());
        var details = body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details");
        Assert.Equal(1, details.GetProperty("end_of_turn_kept").GetInt32());
        Assert.False(details.TryGetProperty("tool_call_from_reasoning", out _));
        Assert.Equal("stop", body.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public void End_Of_Turn_Text_Ids_Are_Plain_Characters()
    {
        using var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        var ids = tokenizer.EndOfTurnTextIds(QwenIds.ImEnd);
        Assert.NotEqual([QwenIds.ImEnd], ids);
        Assert.Equal("<|im_end|>", tokenizer.Tokenizer.Decode(ids));
        Assert.Equal("<|endoftext|>", tokenizer.Tokenizer.Decode(tokenizer.EndOfTurnTextIds(QwenIds.EndOfText)));
        // Sanity: the special form still encodes to the single added-token id.
        Assert.Equal([QwenIds.ImEnd], tokenizer.EncodePrompt("<|im_end|>"));
    }
}