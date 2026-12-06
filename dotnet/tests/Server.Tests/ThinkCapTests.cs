using System.Text;
using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Thinking;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Drives the think-cap close and serial continuation end-to-end against server/tests/fake_engine.py with
// scripted token ids (no GPU): the cap bounds the first job, close_thinking force-closes and continues on a
// second job, resume_bounded picks up a block the model closed itself, and the no-room / tiny-budget cuts end
// at "length". Mirrors server/tests/test_think_budget.py CloseTest. Submitted payloads (ids, max_tokens) are
// inspected through FAKE_REQUEST_LOG, the equivalent of the Python SequenceBackend's recorded submissions.
[Collection("engine-sequential")]
public class ThinkCapTests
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

    // One harness per test: the fake engine reads its scripts from the environment at startup. tokensCsv and
    // finishCsv carry one ";"-separated entry per submitted job (the last repeats). minThinkingTokens 0 mirrors
    // the Python Service default (skip rule off); thinkingAnswerRoom / maxThinkingTokens are operator settings.
    private static Harness Build(string tokensCsv, string finishCsv, int? thinkingAnswerRoom = null,
        int? maxThinkingTokens = null, int minThinkingTokens = 0)
    {
        FakeEngineEnv.Clear();
        var logPath = Path.Combine(Path.GetTempPath(), $"crucible_cap_{Guid.NewGuid():N}.jsonl");
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", Context.ToString());
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");
        Environment.SetEnvironmentVariable("FAKE_TOKENS", tokensCsv);
        Environment.SetEnvironmentVariable("FAKE_FINISH", finishCsv);
        Environment.SetEnvironmentVariable("FAKE_REQUEST_LOG", logPath);

        var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: Context);
        var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        var driver = new GenerationDriver(backend, tokenizer);
        return new Harness(backend, tokenizer,
            new ChatService(tokenizer, driver, "qwen", minThinkingTokens: minThinkingTokens,
                thinkingAnswerRoom: thinkingAnswerRoom, maxThinkingTokens: maxThinkingTokens), logPath);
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
    private static JsonDocument RoundTrip(Dictionary<string, object?> body) => JsonDocument.Parse(JsonSerializer.Serialize(body));

    // The forced close: its end-tag index splits the charged tokens (sentence + end tag) from the trailing
    // newlines that land on the answer side and are not charged to reasoning.
    private static (IReadOnlyList<int> Close, int Charged) CloseParts(ModelTokenizer t)
    {
        var close = t.ThinkCloseIds();
        var list = close.ToList();
        return (close, list.IndexOf(ThinkEndId) + 1);
    }

    private static int[] AnswerTail(ModelTokenizer t) => [.. t.EncodePrompt(AnswerText), QwenIds.ImEnd];

    [Fact]
    public async Task Request_Budget_Closes_And_Continues()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var (close, charged) = CloseParts(probe);
        var reason = Filler(probe, 10);
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv(reason, AnswerTail(probe)), "length;stop");

        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":2048,"max_thinking_tokens":10}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var subs = Submissions(h);
        Assert.Equal(2, subs.Count);
        Assert.Equal(10, subs[0].MaxTokens); // the cap bounds the first job
        var room = 2048 - 10 - close.Count;
        Assert.Equal(room, subs[1].MaxTokens);
        // The continuation prefills the prompt, the generated reasoning and the close (canonical or generated).
        Assert.True(subs[1].Ids.Take(plan.Ids.Length).SequenceEqual(plan.Ids));
        Assert.True(subs[1].Ids.Length >= plan.Ids.Length + 10 + 1);
        Assert.Contains(ThinkEndId, subs[1].Ids.Skip(plan.Ids.Length));

        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Equal(AnswerPlain, choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Contains(ThinkBudget.QwenBudgetSentence, choice.GetProperty("message").GetProperty("reasoning_content").GetString());

        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(10 + close.Count + answer.Length + 1, usage.GetProperty("completion_tokens").GetInt32());
        var details = usage.GetProperty("completion_tokens_details");
        Assert.Equal(10 + charged, details.GetProperty("reasoning_tokens").GetInt32());
        Assert.Equal(10, details.GetProperty("reasoning_closed_at").GetInt32());
        Assert.Equal("max_thinking_tokens", details.GetProperty("reasoning_closed_by").GetString());
    }

    [Fact]
    public async Task Answer_Room_Closes_And_Continues()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var (close, charged) = CloseParts(probe);
        var reason = Filler(probe, 1024); // max_tokens 2048 leaves a 1024-token room: the block closes there
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv(reason, AnswerTail(probe)), "length;stop");

        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":2048}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var subs = Submissions(h);
        Assert.Equal(2, subs.Count);
        Assert.Equal(1024, subs[0].MaxTokens);
        Assert.Equal(2048 - 1024 - close.Count, subs[1].MaxTokens);

        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(1024 + close.Count + answer.Length + 1, usage.GetProperty("completion_tokens").GetInt32());
        var details = usage.GetProperty("completion_tokens_details");
        Assert.Equal(1024 + charged, details.GetProperty("reasoning_tokens").GetInt32());
        Assert.Equal(1024, details.GetProperty("reasoning_closed_at").GetInt32());
        Assert.Equal("answer_room", details.GetProperty("reasoning_closed_by").GetString());
        Assert.Equal(AnswerPlain, body.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task Model_That_Closes_Itself_Is_Untouched()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 5);
        var answer = probe.EncodePrompt(AnswerText);
        // The model writes its own end tag well before the cap, then the answer and the end-of-turn token.
        var script = reason.Concat([ThinkEndId]).Concat(answer).Append(QwenIds.ImEnd).ToArray();
        using var h = Build(Csv(script), "stop");

        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":2048}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h)); // no continuation: the reply ended on its own
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Equal(AnswerPlain, choice.GetProperty("message").GetProperty("content").GetString());
        var details = body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details");
        Assert.Equal(6, details.GetProperty("reasoning_tokens").GetInt32()); // 5 reasoning + the end tag
        Assert.False(details.TryGetProperty("reasoning_closed_at", out _)); // the server did not close it
    }

    [Fact]
    public async Task Tiny_Budget_Truncates_The_Close()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 3);
        using var h = Build(Csv(reason), "length");

        // max_tokens 3: the cap closes at token 1, only part of the close fits, and no room is left to continue.
        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":3}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h));
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("length", choice.GetProperty("finish_reason").GetString());
        var usage = body.RootElement.GetProperty("usage");
        Assert.Equal(3, usage.GetProperty("completion_tokens").GetInt32());
        var details = usage.GetProperty("completion_tokens_details");
        Assert.Equal(3, details.GetProperty("reasoning_tokens").GetInt32());
        Assert.False(details.TryGetProperty("reasoning_closed_at", out _)); // only part of the close fit: no close claimed
    }

    [Fact]
    public async Task Budget_Equal_To_Max_Tokens_Writes_No_Close()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 40);
        using var h = Build(Csv(reason), "length", thinkingAnswerRoom: 0);

        // The budget equals max_tokens with the room off: the cap is not a bound, so the job runs to max_tokens
        // and the close has no room. The reply ends at "length" with no close marker.
        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":40,"max_thinking_tokens":40}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        Assert.Single(Submissions(h));
        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("length", choice.GetProperty("finish_reason").GetString());
        var details = body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details");
        Assert.Equal(40, details.GetProperty("reasoning_tokens").GetInt32());
        Assert.False(details.TryGetProperty("reasoning_closed_at", out _));
    }

    [Fact]
    public async Task Stream_Sends_Nothing_Past_The_Close()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var (close, _) = CloseParts(probe);
        var reason = Filler(probe, 10);
        using var h = Build(Csv(reason, AnswerTail(probe)), "length;stop");

        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":2048,"max_thinking_tokens":10,"stream":true,"stream_options":{"include_usage":true}}"""));
        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(plan.Request, plan.Ids))
            frames.Add(frame);

        var chunks = DataChunks(frames);
        var reasoning = JoinedReasoning(chunks);
        Assert.Equal(1, reasoning.Split(ThinkBudget.QwenBudgetSentence).Length - 1); // the close sentence appears once
        Assert.DoesNotContain("</think>", reasoning + JoinedContent(chunks));
        Assert.Equal(AnswerPlain, JoinedContent(chunks));
        var usageChunk = Assert.Single(chunks, c => c.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object);
        Assert.Equal(10, usageChunk.GetProperty("usage").GetProperty("completion_tokens_details").GetProperty("reasoning_closed_at").GetInt32());
        Assert.Equal(2048 - 10 - close.Count, Submissions(h)[1].MaxTokens);
    }

    [Fact]
    public async Task Resume_Bounded_Continues_A_Self_Closed_Block()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var reason = Filler(probe, 5);
        // The model closes its own block at token 6, then writes four answer tokens; the bounded job runs out
        // at the cap (10) with "length", so resume_bounded continues from the prompt and the output so far.
        var tail = Enumerable.Repeat(reason[0], 4).ToArray();
        var script = reason.Concat([ThinkEndId]).Concat(tail).ToArray();
        var answer = probe.EncodePrompt(AnswerText);
        using var h = Build(Csv(script, [.. answer, QwenIds.ImEnd]), "length;stop");

        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":2048,"max_thinking_tokens":10}"""));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var subs = Submissions(h);
        Assert.Equal(2, subs.Count);
        Assert.Equal(10, subs[0].MaxTokens);
        Assert.Equal(2048 - 10, subs[1].MaxTokens); // room = max_tokens - the output so far
        // resume_bounded never prefills canonically: the continuation is the prompt plus the generated output.
        Assert.Equal(plan.Ids.Length + 10, subs[1].Ids.Length);
        Assert.True(subs[1].Ids.Take(plan.Ids.Length).SequenceEqual(plan.Ids));

        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Contains(AnswerPlain, choice.GetProperty("message").GetProperty("content").GetString());
        var details = body.RootElement.GetProperty("usage").GetProperty("completion_tokens_details");
        Assert.Equal(6, details.GetProperty("reasoning_tokens").GetInt32()); // 5 reasoning + the model's own end tag
        Assert.False(details.TryGetProperty("reasoning_closed_at", out _)); // the server did not close it
    }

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

    private static JsonElement[] DataChunks(List<string> frames) =>
        [.. frames[..^1].Select(f => JsonDocument.Parse(f["data: ".Length..^2]).RootElement)];
}