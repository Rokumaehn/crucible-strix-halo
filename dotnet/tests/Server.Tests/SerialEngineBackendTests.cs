using System.Text.Json;
using Server.Engine;
using Xunit;

namespace Server.Tests;

// Drives SerialEngineBackend against server/tests/fake_engine.py (no GPU). Mirrors the protocol
// behaviors the Python backend tests cover: handshake, token/done/error, stop ids, reject,
// invalid/oversized events, wrong context, and the server-side line-size guard.
[Collection("engine-sequential")]
public class SerialEngineBackendTests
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

    private static void SetFakeEnv(Dictionary<string, string?> vars)
    {
        foreach (var name in FakeVars) Environment.SetEnvironmentVariable(name, null);
        foreach (var (name, value) in vars) Environment.SetEnvironmentVariable(name, value);
    }

    private static EngineLaunch FakeLaunch() => new(PythonPath, new[] { FakeEnginePath });

    private static async Task<List<JsonElement>> Collect(EngineJob job)
    {
        var events = new List<JsonElement>();
        await foreach (var ev in job.Events.Reader.ReadAllAsync())
        {
            events.Add(ev);
            var kind = ev.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (kind is "done" or "error") break;
        }
        return events;
    }

    private static string Kind(JsonElement ev) =>
        ev.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";

    [Fact]
    public async Task Handshake_Validates_Ready()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0" });
        using var backend = new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32);
        Assert.Equal(32, backend.Context);
        Assert.Equal(248320, backend.Model.Vocab);
        Assert.Equal(248044, backend.Model.Eos);
        Assert.True(backend.CacheTail);
        var job = backend.Submit(new Dictionary<string, object?> { ["ids"] = new[] { 1, 2, 3 }, ["max_tokens"] = 1, ["stop_ids"] = Array.Empty<int>() });
        var events = await Collect(job);
        Assert.Equal("done", Kind(events[^1]));
    }

    [Fact]
    public async Task Generate_Emits_Tokens_Then_Done()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0" });
        using var backend = new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32);
        var job = backend.Submit(new Dictionary<string, object?>
        {
            ["ids"] = new[] { 1, 2, 3 }, ["max_tokens"] = 5, ["stop_ids"] = Array.Empty<int>(),
        });
        var events = await Collect(job);
        var tokens = events.Where(e => Kind(e) == "token").Select(e => e.GetProperty("id").GetInt32()).ToArray();
        Assert.Equal(new[] { 4, 5, 6, 7, 8 }, tokens);
        var done = events[^1];
        Assert.Equal("done", Kind(done));
        Assert.Equal(3, done.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(5, done.GetProperty("completion_tokens").GetInt32());
    }

    [Fact]
    public async Task Stop_Token_Ends_Generation_Early()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0" });
        using var backend = new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32);
        var job = backend.Submit(new Dictionary<string, object?>
        {
            ["ids"] = new[] { 1, 2, 3 }, ["max_tokens"] = 5, ["stop_ids"] = new[] { 5 },
        });
        var events = await Collect(job);
        var tokens = events.Where(e => Kind(e) == "token").Select(e => e.GetProperty("id").GetInt32()).ToArray();
        Assert.Equal(new[] { 4, 5 }, tokens);
        Assert.Equal(2, events[^1].GetProperty("completion_tokens").GetInt32());
    }

    [Fact]
    public async Task Reject_Token_Yields_Generic_Error()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0", ["FAKE_REJECT_TOKEN"] = "3", ["FAKE_REJECT_TEXT"] = "internal limit" });
        using var backend = new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32);
        var job = backend.Submit(new Dictionary<string, object?>
        {
            ["ids"] = new[] { 1, 2, 3 }, ["max_tokens"] = 5, ["stop_ids"] = Array.Empty<int>(),
        });
        var events = await Collect(job);
        Assert.Equal("error", Kind(events[^1]));
        // RA-13: the engine's own text is log-only; the client sees the generic message.
        Assert.Equal(EngineMessages.EngineRejected, events[^1].GetProperty("error").GetString());
    }

    [Fact]
    public void Wrong_Context_Aborts_Startup()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32" });
        Assert.Throws<ProtocolError>(() => new SerialEngineBackend(FakeLaunch(), "ckpt", context: 31).Dispose());
    }

    [Fact]
    public void Invalid_Json_Is_Fatal()
    {
        SetFakeEnv(new() { ["FAKE_ENGINE_MODE"] = "invalid-json" });
        Assert.Throws<ProtocolError>(() => new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32).Dispose());
    }

    [Fact]
    public void Oversized_Event_Is_Fatal()
    {
        SetFakeEnv(new() { ["FAKE_ENGINE_MODE"] = "oversized" });
        Assert.Throws<ProtocolError>(() => new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32).Dispose());
    }

    [Fact]
    public void Oversized_Request_Rejected_Before_Send()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_LINE_LIMIT"] = "2048" });
        using var backend = new SerialEngineBackend(FakeLaunch(), "ckpt", context: 32);
        Assert.Equal(2048, backend.EngineLineBytes);
        var ids = Enumerable.Range(1, 2000).ToArray(); // a payload well over the 2048-byte line limit
        Assert.Throws<RequestTooLargeException>(() => backend.Submit(new Dictionary<string, object?>
        {
            ["ids"] = ids, ["max_tokens"] = 1, ["stop_ids"] = Array.Empty<int>(),
        }));
    }
}
