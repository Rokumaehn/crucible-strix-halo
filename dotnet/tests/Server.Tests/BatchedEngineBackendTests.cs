using System.Text.Json;
using Server.Engine;
using Xunit;

namespace Server.Tests;

// Drives BatchedEngineBackend against server/tests/fake_batch_engine.py (no GPU). Covers the core
// op dialect: the batch-v1 handshake, open/prefill/step to completion, multi-stream steps, close,
// the idle ping, an open rejection, and a startup admission refusal.
[Collection("engine-sequential")]
public class BatchedEngineBackendTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !(dir.Name == "dotnet" && Directory.Exists(Path.Combine(dir.Parent!.FullName, "server"))))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.Parent!.FullName;
    }

    private static string PythonPath => Path.Combine(RepoRoot(), ".venv", "Scripts", "python.exe");
    private static string FakeEnginePath => Path.Combine(RepoRoot(), "server", "tests", "fake_batch_engine.py");

    private static void SetFakeEnv(Dictionary<string, string?> vars)
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>()
                     .Where(name => name.StartsWith("FAKE_", StringComparison.Ordinal)).ToArray())
            Environment.SetEnvironmentVariable(name, null);
        foreach (var (name, value) in vars) Environment.SetEnvironmentVariable(name, value);
    }

    private static EngineLaunch FakeLaunch() => new(PythonPath, new[] { FakeEnginePath });

    private static string Kind(JsonElement ev) =>
        ev.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";

    private static async Task<List<JsonElement>> Drain(BatchSession session)
    {
        var events = new List<JsonElement>();
        await foreach (var ev in session.Events.Reader.ReadAllAsync())
        {
            events.Add(ev);
            if (Kind(ev) is "done" or "error") break;
        }
        return events;
    }

    private static int[] Tokens(List<JsonElement> events) =>
        events.Where(e => Kind(e) == "token").Select(e => e.GetProperty("id").GetInt32()).ToArray();

    [Fact]
    public async Task Handshake_Validates_Batch_Ready()
    {
        SetFakeEnv(new() { ["FAKE_SLOT_CONTEXTS"] = "128,128" });
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2);
        Assert.Equal(128, backend.Context);
        Assert.Equal(2, backend.Streams);
        Assert.Equal(4096, backend.PrefillRows);
        Assert.Equal(new[] { 128, 128 }, backend.SlotContexts);
        Assert.Equal(248320, backend.Model.Vocab);
        Assert.Equal(248044, backend.Model.Eos);
        Assert.True(backend.CacheTail);

        var session = backend.Open(new[] { 1, 2, 3 }, maxTokens: 1);
        Assert.Equal(1, session.Generation);
        Assert.Equal(128, session.SlotContext);
        backend.Generate(session);
        var events = await Drain(session);
        Assert.Equal(new[] { 4 }, Tokens(events));
        Assert.Equal("done", Kind(events[^1]));
    }

    [Fact]
    public async Task Generate_Emits_Tokens_Then_Done()
    {
        SetFakeEnv(new());
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2);
        var session = backend.Open(new[] { 1, 2, 3 }, maxTokens: 5);
        backend.Generate(session);
        var events = await Drain(session);
        Assert.Equal(new[] { 4, 5, 6, 7, 8 }, Tokens(events));
        var done = events[^1];
        Assert.Equal("done", Kind(done));
        Assert.Equal(3, done.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(5, done.GetProperty("completion_tokens").GetInt32());
        Assert.Equal("length", done.GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task Multi_Stream_Steps_Correlate_By_Request_Id()
    {
        SetFakeEnv(new());
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2);
        var a = backend.Open(new[] { 1, 2, 3 }, maxTokens: 3);
        var b = backend.Open(new[] { 10, 20 }, maxTokens: 3);
        Assert.NotEqual(a.RequestId, b.RequestId);

        while (!a.Done && a.Prefilled < a.PromptLength) backend.Prefill(a);
        while (!b.Done && b.Prefilled < b.PromptLength) backend.Prefill(b);
        while ((!a.Done && !a.Released) || (!b.Done && !b.Released)) backend.Step(new[] { a, b });

        var eventsA = await Drain(a);
        var eventsB = await Drain(b);
        Assert.Equal(new[] { 4, 5, 6 }, Tokens(eventsA));
        Assert.Equal(new[] { 21, 22, 23 }, Tokens(eventsB));
        Assert.Equal("done", Kind(eventsA[^1]));
        Assert.Equal("done", Kind(eventsB[^1]));
    }

    [Fact]
    public void Close_Frees_The_Slot()
    {
        SetFakeEnv(new() { ["FAKE_SLOT_CONTEXTS"] = "128" });
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 1);
        var first = backend.Open(new[] { 1, 2, 3 }, maxTokens: 5);
        backend.Close(first);
        Assert.True(first.Released);
        // The slot is free again: a second open on the single-slot engine succeeds.
        var second = backend.Open(new[] { 1, 2, 3 }, maxTokens: 5);
        Assert.True(second.Generation > 0);
    }

    [Fact]
    public void Ping_Round_Trips()
    {
        SetFakeEnv(new() { ["FAKE_PING"] = "1" });
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2);
        Assert.True(backend.PingOp);
        backend.Ping();
        backend.Ping();
    }

    [Fact]
    public void Ping_Wrong_Boundary_Is_Fatal()
    {
        SetFakeEnv(new() { ["FAKE_PING"] = "1", ["FAKE_PING_REPLY"] = "wrong" });
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2);
        Assert.Throws<ProtocolError>(() => backend.Ping());
    }

    [Fact]
    public async Task Reject_At_Open_Yields_Generic_Error()
    {
        SetFakeEnv(new() { ["FAKE_REJECT_TOKEN"] = "3", ["FAKE_REJECT_TEXT"] = "internal limit" });
        using var backend = new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2);
        var session = backend.Open(new[] { 1, 2, 3 }, maxTokens: 5);
        var events = await Drain(session);
        Assert.Equal("error", Kind(events[^1]));
        Assert.Equal(EngineMessages.EngineRejected, events[^1].GetProperty("error").GetString());
    }

    [Fact]
    public void Admission_Refused_Aborts_Startup()
    {
        SetFakeEnv(new() { ["FAKE_ADMISSION_REFUSED"] = "1" });
        Assert.Throws<AdmissionRefused>(() =>
            new BatchedEngineBackend(FakeLaunch(), "ckpt", context: 128, streams: 2).Dispose());
    }

    [Fact]
    public void Wrong_Protocol_Aborts_Startup()
    {
        // A serial engine (fake_engine.py) reports no batch protocol; the batch backend must refuse it.
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "128" });
        var launch = new EngineLaunch(PythonPath, new[] { Path.Combine(RepoRoot(), "server", "tests", "fake_engine.py") });
        Assert.Throws<ProtocolError>(() => new BatchedEngineBackend(launch, "ckpt", context: 128, streams: 1).Dispose());
    }
}
