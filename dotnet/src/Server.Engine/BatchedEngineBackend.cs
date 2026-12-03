using System.Text.Json;
using System.Threading.Channels;

namespace Server.Engine;

// One request leased to the batch engine. The driver writes token/done/error events into Events;
// the HTTP layer reads them. Generation is the engine's slot_generation, set by the opened event;
// a stale event (a recycled slot) is dropped by the backend.
public sealed class BatchSession
{
    public required long RequestId { get; init; }
    public int Generation { get; set; }
    public int SlotContext { get; set; }
    public required int PromptLength { get; init; }
    public required int MaxTokens { get; init; }
    public int Prefilled { get; set; }
    public bool Done { get; set; }
    public bool Released { get; set; }

    public Channel<JsonElement> Events { get; } = Channel.CreateUnbounded<JsonElement>();
    public CancellationTokenSource Cancel { get; } = new();
}

// One resident batch engine driven by the op dialect (open/prefill/step/verify_step/spec_step/
// close/ping). Commands are synchronous: the backend writes one command line and reads events until
// the matching batch_end boundary, correlating events by request_id and slot_generation. Transport
// and protocol only; policy fields are built by the HTTP layer. Core dialect (server/batch_backend.py);
// the disk tier, tiers, checkpoints, image slices, dead ends, interleaved prefill and draft stats are
// not driven here.
public sealed class BatchedEngineBackend : IDisposable
{
    private readonly EngineProcess _process;
    private readonly Dictionary<long, BatchSession> _sessions = new();
    private readonly TimeSpan _readyTimeout;
    private readonly TimeSpan _eventTimeout;
    private readonly object _gate = new();
    private long _nextId;
    private volatile string? _fatal;
    private int _closed;

    public int Context { get; }
    public int Streams { get; }
    public int PrefillRows { get; }
    public int[] SlotContexts { get; }
    public BatchReady Ready { get; }
    public ModelInfo Model => Ready.Model;
    public int? EngineLineBytes => Ready.LineBytes;
    public bool CacheTail => Ready.CacheTail;
    public bool PingOp => Ready.PingOp;
    public bool StateDisk => Ready.StateDisk;
    public string? Fatal => _fatal ?? _process.Fatal;

    public BatchedEngineBackend(EngineLaunch launch, string checkpoint, int context = 32768, int streams = 8,
        int? conversationCacheMib = null, int? prefill = null, IReadOnlyList<string>? engineOptions = null,
        TimeSpan? readyTimeout = null, TimeSpan? eventTimeout = null)
    {
        Context = context;
        Streams = streams;
        _readyTimeout = readyTimeout ?? TimeSpan.FromSeconds(300);
        _eventTimeout = eventTimeout ?? TimeSpan.FromSeconds(300);

        var serveArgs = new List<string> { "serve", checkpoint, "--ctx", context.ToString(), "--streams", streams.ToString() };
        if (conversationCacheMib is > 0) serveArgs.AddRange(["--conversation-cache-mib", conversationCacheMib.Value.ToString()]);
        if (prefill is not null) serveArgs.AddRange(["--prefill", prefill.Value.ToString()]);
        if (engineOptions is not null) serveArgs.AddRange(engineOptions);

        var environment = launch.Environment ?? FilteredEnvironment();
        _process = new EngineProcess(launch with { Environment = environment }, serveArgs);

        try
        {
            var ready = ReadEvent(_readyTimeout);
            Ready = BatchReadyParser.Parse(ready, context, streams, EngineConstants.StopIds);
        }
        catch
        {
            _process.Dispose();
            throw;
        }
        PrefillRows = Ready.PrefillRows;
        SlotContexts = Ready.SlotContexts;
    }

    private static IReadOnlyDictionary<string, string?> FilteredEnvironment()
    {
        var current = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            current[(string)entry.Key] = entry.Value as string;
        return EngineEnvironment.Filter(current).Kept;
    }

    public BatchSession Open(IReadOnlyList<int> ids, int maxTokens, int spec = 0, IReadOnlyList<int>? stopIds = null)
    {
        var request = new Dictionary<string, object?>
        {
            ["ids"] = ids, ["max_tokens"] = maxTokens, ["spec"] = spec,
            ["stop_ids"] = stopIds ?? Array.Empty<int>(),
        };
        return Open(request);
    }

    public BatchSession Open(IReadOnlyDictionary<string, object?> request)
    {
        var id = Interlocked.Increment(ref _nextId);
        var ids = (IReadOnlyList<int>)request["ids"]!;
        var session = new BatchSession
        {
            RequestId = id,
            PromptLength = ids.Count,
            MaxTokens = (int)request["max_tokens"]!,
        };
        lock (_gate) _sessions[id] = session;
        var payload = new Dictionary<string, object?> { ["op"] = "open", ["request_id"] = id, ["request"] = request };
        RunCommand("open", payload, new[] { id });
        if (session.Generation == 0 && !session.Released)
            throw new ProtocolError("The engine omitted a sequence lease.");
        return session;
    }

    public int Prefill(BatchSession session)
    {
        var payload = new Dictionary<string, object?> { ["op"] = "prefill", ["request_id"] = session.RequestId };
        var cursor = RunCommand("prefill", payload, new[] { session.RequestId });
        if (cursor is { } value) session.Prefilled = value;
        return session.Prefilled;
    }

    public void Step(IReadOnlyList<BatchSession> sessions) => Decode("step", sessions);
    public void VerifyStep(IReadOnlyList<BatchSession> sessions) => Decode("verify_step", sessions);

    private void Decode(string op, IReadOnlyList<BatchSession> sessions)
    {
        var ids = sessions.Where(s => !s.Done && !s.Released).Select(s => s.RequestId).ToArray();
        if (ids.Length == 0) return;
        var payload = new Dictionary<string, object?> { ["op"] = op, ["request_ids"] = ids };
        RunCommand(op, payload, ids);
    }

    public void SpecStep(BatchSession session)
    {
        if (session.Done || session.Released) return;
        var payload = new Dictionary<string, object?> { ["op"] = "spec_step", ["request_id"] = session.RequestId };
        RunCommand("spec_step", payload, new[] { session.RequestId });
    }

    public void Close(BatchSession session)
    {
        if (session.Released) return;
        var payload = new Dictionary<string, object?> { ["op"] = "close", ["request_id"] = session.RequestId };
        RunCommand("close", payload, new[] { session.RequestId });
        Release(session, complete: false);
    }

    public void Ping()
    {
        var payload = new Dictionary<string, object?> { ["op"] = "ping" };
        RunCommand("ping", payload, Array.Empty<long>());
    }

    // Drive one request to completion: prefill in chunks (the final chunk emits the first token),
    // then step until the engine reports done.
    public void Generate(BatchSession session)
    {
        while (!session.Done && session.Prefilled < session.PromptLength) Prefill(session);
        while (!session.Done) Step(new[] { session });
    }

    private int? RunCommand(string op, Dictionary<string, object?> payload, IReadOnlyList<long> selected)
    {
        if (Fatal is not null) throw new ProtocolError("The engine is not available. Check its stderr log.");
        var selectedSet = selected.ToHashSet();
        var json = JsonSerializer.Serialize(payload);
        var limit = EngineLineBytes ?? EngineConstants.EngineLineBytes;
        if (json.Length + EngineConstants.LineWrapperBytes > limit)
            throw new RequestTooLargeException("The request is too large for the engine. Send a shorter prompt.");

        int? cursor = null;
        try
        {
            _process.WriteLineAsync(json).GetAwaiter().GetResult();
            while (true)
            {
                var ev = ReadEvent(_eventTimeout);
                var kind = Kind(ev);

                if (kind == "batch_end")
                {
                    if (GetString(ev, "op") != op)
                        throw new ProtocolError("The engine returned the wrong batch boundary.");
                    if (ev.TryGetProperty("cursor", out var c) && c.TryGetInt32(out var cv)) cursor = cv;
                    break;
                }
                if (kind == "batch_part")
                    throw new ProtocolError("The engine returned an unexpected decode pass boundary.");

                var rid = GetLong(ev, "request_id");

                if (kind == "error")
                {
                    var recoverable = ev.TryGetProperty("recoverable", out var r) &&
                        (r.ValueKind == JsonValueKind.True || (r.ValueKind == JsonValueKind.Number && r.GetInt32() == 1));
                    // A request-level error names its request_id; an open rejection names none and applies to the
                    // single request being opened (the engine refused it before it leased a slot).
                    BatchSession? target = null;
                    if (rid is not null && _sessions.TryGetValue(rid.Value, out var byId)) target = byId;
                    else if (op == "open" && selected.Count == 1 && _sessions.TryGetValue(selected[0], out var opening))
                        target = opening;
                    if (target is null || !recoverable)
                        throw new ProtocolError("The engine rejected the batch command. Check its stderr log.");
                    Deliver(target, ErrorEvent(EngineMessages.EngineRejected), terminal: true);
                    Release(target, complete: true);
                    continue;
                }

                if (rid is null || !selectedSet.Contains(rid.Value) || !_sessions.TryGetValue(rid.Value, out var session))
                    throw new ProtocolError("The engine returned an event for an unselected request.");

                var generation = GetInt(ev, "slot_generation") ?? -1;
                if (kind == "opened")
                {
                    if (op != "open" || session.Generation != 0)
                        throw new ProtocolError("The engine returned an unexpected sequence lease.");
                    session.Generation = generation;
                    session.SlotContext = GetInt(ev, "slot_context") ?? 0;
                    continue;
                }
                if (generation != session.Generation)
                    throw new ProtocolError("The engine returned a stale sequence event.");

                if (kind == "token")
                {
                    var token = GetInt(ev, "id") ?? -1;
                    if (token < 0 || token >= Model.Vocab)
                        throw new ProtocolError("The engine returned an invalid batch token.");
                    Deliver(session, ev, terminal: false);
                    continue;
                }
                if (kind == "done")
                {
                    session.Done = true;
                    Deliver(session, ev, terminal: true);
                    Release(session, complete: true);
                    continue;
                }
                throw new ProtocolError("The engine returned an unexpected batch event.");
            }
        }
        catch (ProtocolError)
        {
            _fatal ??= "The batch engine command failed. Restart the server and check its stderr log.";
            throw;
        }
        catch (Exception error)
        {
            _fatal ??= error.Message;
            throw new ProtocolError(_fatal);
        }
        return cursor;
    }

    private void Deliver(BatchSession session, JsonElement ev, bool terminal)
    {
        if (session.Cancel.IsCancellationRequested && !terminal) return;
        session.Events.Writer.TryWrite(ev);
    }

    private void Release(BatchSession session, bool complete)
    {
        session.Released = true;
        lock (_gate) _sessions.Remove(session.RequestId);
        if (complete) session.Events.Writer.TryComplete();
    }

    private JsonElement ReadEvent(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            return _process.Events.ReadAsync(cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (ChannelClosedException)
        {
            throw new ProtocolError(_process.Fatal ?? "The engine was stopped.");
        }
        catch (OperationCanceledException)
        {
            throw new ProtocolError("The engine did not respond in time.");
        }
    }

    private static JsonElement ErrorEvent(string message)
    {
        using var doc = JsonDocument.Parse($"{{\"event\":\"error\",\"error\":{JsonSerializer.Serialize(message)}}}");
        return doc.RootElement.Clone();
    }

    private static string Kind(JsonElement ev) => GetString(ev, "event") ?? "";

    private static string? GetString(JsonElement ev, string name) =>
        ev.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int? GetInt(JsonElement ev, string name) =>
        ev.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static long? GetLong(JsonElement ev, string name) =>
        ev.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _process.Dispose();
        lock (_gate)
        {
            foreach (var session in _sessions.Values) session.Events.Writer.TryComplete();
            _sessions.Clear();
        }
    }
}
