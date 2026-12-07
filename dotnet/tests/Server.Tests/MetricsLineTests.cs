using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Captures the server-log lines a finished turn writes (ServerLog.Emit, server/metrics.py): the tool
// fallback error line, the tool pass line, and the end-of-turn kept line. The sink swap is safe because
// the assembly runs sequentially (AssemblyInfo disables parallelization).
[Collection("engine-sequential")]
public class MetricsLineTests : IDisposable
{
    private const int Context = 4096;
    private const int ThinkEndId = 248069; // </think>
    private const string AnswerText = "\n\nThe sum is 42.";
    private const string Prose = "I will read it.\n";

    private readonly List<string> _lines = [];
    private readonly Action<string>? _original = ServerLog.Emit;

    public MetricsLineTests() => ServerLog.Emit = _lines.Add;

    public void Dispose() => ServerLog.Emit = _original;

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
        public void Dispose()
        {
            _backend.Dispose();
            Tokenizer.Dispose();
        }
    }

    private static Harness Build(string tokensCsv, string finish)
    {
        FakeEngineEnv.Clear();
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", Context.ToString());
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");
        Environment.SetEnvironmentVariable("FAKE_TOKENS", tokensCsv);
        Environment.SetEnvironmentVariable("FAKE_FINISH", finish);

        var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: Context);
        var tokenizer = new ModelTokenizer(TokenizerPath, TemplatePath);
        var driver = new GenerationDriver(backend, tokenizer);
        return new Harness(backend, tokenizer, new ChatService(tokenizer, driver, "qwen", minThinkingTokens: 0));
    }

    // A script of text pieces: strings encode through the tokenizer.
    private static string Script(ModelTokenizer tokenizer, params string[] pieces) =>
        string.Join(",", pieces.SelectMany(tokenizer.EncodePrompt));

    private static Request Chat(string json) => RequestValidator.ValidateChat(JsonDocument.Parse(json).RootElement, "qwen");

    // One function tool, "read", taking a path and an optional offset.
    private const string Tools = """
        [{"type":"function","function":{"name":"read","description":"Read a file","parameters":{"type":"object",
          "properties":{"path":{"type":"string"},"offset":{"type":"integer"}},"required":["path"]}}}]
        """;

    private static string Body() =>
        "{\"messages\":[{\"role\":\"user\",\"content\":\"Read a.py\"}],\"max_tokens\":64,\"tools\":" + Tools + "}";

    // The checkpoint call form (server/tool_frame.py), assembled from its constants (see ToolHttpTests).
    private static string Call(string name, params (string Key, string Value)[] parameters)
    {
        var text = ToolFrame.Start + "\n" + "<" + "function=" + name + ">\n";
        foreach (var (key, value) in parameters)
            text += ToolFrame.ParameterOpen + key + ">\n" + value + "\n" + ToolFrame.ParameterClose + "\n";
        return text + ToolFrame.FunctionClose + "\n" + ToolFrame.End;
    }

    private static JsonDocument ParseLine(string line, string prefix)
    {
        Assert.StartsWith(prefix, line);
        return JsonDocument.Parse(line[prefix.Length..]);
    }

    [Fact]
    public async Task Fallback_Writes_An_Error_Line()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var dup = Call("read", ("path", "a.py"), ("path", "b.py"));
        using var h = Build(Script(probe, Prose, dup), "length");

        var plan = h.Service.Prepare(Chat(Body()));
        await h.Service.CompleteAsync(plan.Request, plan.Ids);

        using var doc = ParseLine(Assert.Single(_lines, l => l.StartsWith("crucible_error ")), "crucible_error ");
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("request_id").ValueKind);
        Assert.Equal(200, root.GetProperty("status").GetInt32());
        Assert.False(root.GetProperty("streamed").GetBoolean());
        Assert.Equal("tool_call_fallback", root.GetProperty("error").GetString());
        Assert.Equal("duplicate_parameter", root.GetProperty("invalid").GetString());
        Assert.Equal(probe.EncodePrompt(Prose).Length + probe.EncodePrompt(dup).Length,
            root.GetProperty("completion_tokens").GetInt32());
    }

    [Fact]
    public async Task Tool_Pass_Writes_A_Tool_Pass_Line()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        using var h = Build(Script(probe, Prose, Call("nosuch", ("path", "a.py"))), "length");

        var plan = h.Service.Prepare(Chat(Body()));
        await h.Service.CompleteAsync(plan.Request, plan.Ids);

        using var doc = ParseLine(Assert.Single(_lines, l => l.StartsWith("crucible_tool_pass ")), "crucible_tool_pass ");
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("request_id").ValueKind);
        Assert.False(root.GetProperty("streamed").GetBoolean());
        Assert.Equal(1, root.GetProperty("calls").GetInt32());
        Assert.Equal(["unknown_function"], root.GetProperty("reasons").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Kept_Token_Writes_A_Log_Line()
    {
        using var probe = new ModelTokenizer(TokenizerPath, TemplatePath);
        var text = probe.EndOfTurnTextIds(QwenIds.ImEnd);
        var reason = Enumerable.Repeat(probe.EncodePrompt("thinking")[0], 3).ToArray();
        var answer = probe.EncodePrompt(AnswerText);
        var tokens = string.Join(";", [
            string.Join(",", [.. reason, QwenIds.ImEnd]),
            string.Join(",", [ThinkEndId, .. answer, QwenIds.ImEnd]),
        ]);
        using var h = Build(tokens, "stop");

        var plan = h.Service.Prepare(Chat("""{"messages":[{"role":"user","content":"Hi"}],"enable_thinking":true,"max_tokens":2048}"""));
        await h.Service.CompleteAsync(plan.Request, plan.Ids);

        using var doc = ParseLine(Assert.Single(_lines, l => l.StartsWith("crucible_end_of_turn_kept ")), "crucible_end_of_turn_kept ");
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("request_id").ValueKind);
        Assert.Equal("reasoning", root.GetProperty("where").GetString());
        Assert.Equal(reason.Length + text.Length, root.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(1, root.GetProperty("kept").GetInt32());
    }
}