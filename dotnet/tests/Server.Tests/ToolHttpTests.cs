using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Drives ChatService end-to-end against server/tests/fake_engine.py with a scripted reply that makes tool
// calls: the parsed calls and finish reason of a non-stream reply, the streaming deltas (content without the
// call text, then the tool pieces), and the fallback when the output was not valid calls. Mirrors
// server/tests/test_tools.py ToolOutputTests and server/tests/test_tool_pass.py over the HTTP path.
[Collection("engine-sequential")]
public class ToolHttpTests
{
    private const int Context = 4096;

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

    private static Harness Build(string tokensCsv, string finish = "length")
    {
        FakeEngineEnv.Clear();
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", Context.ToString());
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");
        Environment.SetEnvironmentVariable("FAKE_TOKENS", tokensCsv);
        Environment.SetEnvironmentVariable("FAKE_FINISH", finish);

        var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: Context);
        var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        return new Harness(backend, tokenizer, new ChatService(tokenizer, new GenerationDriver(backend, tokenizer), "qwen"));
    }

    // A script of text pieces: strings encode through the tokenizer.
    private static string Script(ModelTokenizer tokenizer, params string[] pieces) =>
        string.Join(",", pieces.SelectMany(tokenizer.EncodePrompt));

    private static Request Chat(string json) => RequestValidator.ValidateChat(JsonDocument.Parse(json).RootElement, "qwen");
    private static JsonDocument RoundTrip(Dictionary<string, object?> body) => JsonDocument.Parse(JsonSerializer.Serialize(body));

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

    private static string JoinedContent(JsonElement[] chunks)
    {
        var text = "";
        foreach (var delta in Deltas(chunks))
            if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                text += c.GetString();
        return text;
    }

    // One function tool, "read", taking a path and an optional offset.
    private const string Tools = """
        [{"type":"function","function":{"name":"read","description":"Read a file","parameters":{"type":"object",
          "properties":{"path":{"type":"string"},"offset":{"type":"integer"}},"required":["path"]}}}]
        """;

    private static string Body(bool stream = false) =>
        "{\"messages\":[{\"role\":\"user\",\"content\":\"Read a.py\"}],\"max_tokens\":64,\"tools\":" + Tools +
        (stream ? ",\"stream\":true" : "") + "}";

    // The checkpoint call form (server/tool_frame.py). Every tag is assembled from its constants or from
    // parts, never written literally: a literal tag in this file would break the tool-call argument parsing
    // of the harness that carries it.
    private static string Call(string name, params (string Key, string Value)[] parameters)
    {
        var text = ToolFrame.Start + "\n" + "<" + "function=" + name + ">\n";
        foreach (var (key, value) in parameters)
            text += ToolFrame.ParameterOpen + key + ">\n" + value + "\n" + ToolFrame.ParameterClose + "\n";
        return text + ToolFrame.FunctionClose + "\n" + ToolFrame.End;
    }

    private const string Prose = "I will read it.\n";

    [Fact]
    public async Task NonStream_Reply_Makes_Tool_Calls()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, Prose, Call("read", ("path", "a.py"), ("offset", "4"))));
        var plan = h.Service.Prepare(Chat(Body()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var choice = body.RootElement.GetProperty("choices")[0];
        // The engine said "length"; a reply that made calls finishes as "tool_calls" (tool_output.finish).
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        var message = choice.GetProperty("message");
        Assert.Equal(Prose, message.GetProperty("content").GetString());
        var calls = message.GetProperty("tool_calls");
        Assert.Equal(1, calls.GetArrayLength());
        Assert.Equal("function", calls[0].GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(calls[0].GetProperty("id").GetString()));
        var fn = calls[0].GetProperty("function");
        Assert.Equal("read", fn.GetProperty("name").GetString());
        using var arguments = JsonDocument.Parse(fn.GetProperty("arguments").GetString()!);
        Assert.Equal("a.py", arguments.RootElement.GetProperty("path").GetString());
        Assert.Equal(4, arguments.RootElement.GetProperty("offset").GetInt32());
        // Nothing went out as a fallback.
        Assert.False(body.RootElement.GetProperty("usage").TryGetProperty("tool_call_fallback", out _));
    }

    [Fact]
    public async Task Stream_Sends_The_Content_Without_The_Call_Text()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, Prose, Call("read", ("path", "a.py"))));
        var plan = h.Service.Prepare(Chat(Body(stream: true)));

        var frames = new List<string>();
        await foreach (var frame in h.Service.StreamFramesAsync(plan.Request, plan.Ids)) frames.Add(frame);

        var chunks = DataChunks(frames);
        Assert.Equal(Prose, JoinedContent(chunks));
        // The call text never reaches a content delta.
        Assert.DoesNotContain("a.py", JoinedContent(chunks));

        var toolDeltas = Deltas(chunks).Where(d => d.TryGetProperty("tool_calls", out _)).ToList();
        Assert.NotEmpty(toolDeltas);
        var joined = "";
        foreach (var delta in toolDeltas)
            foreach (var call in delta.GetProperty("tool_calls").EnumerateArray())
                if (call.TryGetProperty("function", out var fn) && fn.TryGetProperty("arguments", out var args))
                    joined += args.GetString();
        using var arguments = JsonDocument.Parse(joined);
        Assert.Equal("a.py", arguments.RootElement.GetProperty("path").GetString());

        var finish = chunks.SelectMany(c => c.GetProperty("choices").EnumerateArray())
            .FirstOrDefault(c => c.TryGetProperty("finish_reason", out var r) && r.ValueKind != JsonValueKind.Null);
        Assert.Equal("tool_calls", finish.GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task Output_That_Is_Not_A_Call_Goes_Out_As_Text()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, "Just prose, no call at all."));
        var plan = h.Service.Prepare(Chat(Body()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var choice = body.RootElement.GetProperty("choices")[0];
        Assert.Equal("length", choice.GetProperty("finish_reason").GetString());
        Assert.Equal("Just prose, no call at all.", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.False(choice.GetProperty("message").TryGetProperty("tool_calls", out _));
    }

    [Fact]
    public async Task A_Call_To_An_Undefined_Function_Goes_Out_As_A_Call()
    {
        // An unknown function is a schema-only failure (ToolCalls.UncheckedCodes): the client checks the call
        // against its own schema, so it still goes out and only the prose stays as the content.
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, Prose, Call("nosuch", ("path", "a.py"))));
        var plan = h.Service.Prepare(Chat(Body()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var message = body.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.Equal(Prose, message.GetProperty("content").GetString());
        var calls = message.GetProperty("tool_calls");
        Assert.Equal(1, calls.GetArrayLength());
        Assert.Equal("nosuch", calls[0].GetProperty("function").GetProperty("name").GetString());
        Assert.False(body.RootElement.GetProperty("usage").TryGetProperty("tool_call_fallback", out _));
    }

    [Fact]
    public async Task A_Duplicate_Parameter_Falls_Back_To_Text()
    {
        // A repeated parameter is not a schema-only failure: the output was not valid calls, so all of it is
        // the answer text and the usage names the reason no call came out.
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, Prose, Call("read", ("path", "a.py"), ("path", "b.py"))));
        var plan = h.Service.Prepare(Chat(Body()));
        var body = RoundTrip(await h.Service.CompleteAsync(plan.Request, plan.Ids));

        var choice = body.RootElement.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        Assert.Equal("length", choice.GetProperty("finish_reason").GetString());
        Assert.False(message.TryGetProperty("tool_calls", out _));
        var content = message.GetProperty("content").GetString();
        Assert.StartsWith(Prose, content);
        Assert.Contains("b.py", content);
        var usage = body.RootElement.GetProperty("usage");
        Assert.True(usage.GetProperty("tool_call_fallback").GetBoolean());
        Assert.Equal("duplicate_parameter", usage.GetProperty("tool_call_invalid").GetString());
    }
}