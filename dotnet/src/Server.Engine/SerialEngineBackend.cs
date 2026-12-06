using System.Text.Json;
using System.Threading.Channels;

namespace Server.Engine;

// Raised when a request payload would exceed the engine's JSON-line limit (HTTP maps this to 413).
public sealed class RequestTooLargeException(string message) : Exception(message);

// One resident engine, one FIFO worker, and a bounded event queue per job. Mirrors the serial
// EngineBackend in server/backend.py (transport + protocol only; policy fields are built by the
// HTTP layer and passed through Payload).
public sealed class SerialEngineBackend : IDisposable
{
    private readonly EngineProcess _process;
    private readonly Channel<EngineJob> _jobs = Channel.CreateUnbounded<EngineJob>();
    private readonly Task _worker;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeSpan _readyTimeout;
    private readonly TimeSpan _eventTimeout;
    private volatile string? _fatal;
    private int _closed;

    public int Context { get; }
    public ReadyInfo Ready { get; }
    public ModelInfo Model => Ready.Model;
    public int? EngineLineBytes => Ready.LineBytes;
    public bool CacheTail => Ready.CacheTail;
    public bool ConstraintReady => Ready.ConstraintReady;
    public bool PingOp => Ready.PingOp;
    public string? Fatal => _fatal ?? _process.Fatal;

    public SerialEngineBackend(EngineLaunch launch, string checkpoint, int context = 32768,
        int? conversationCacheMib = null, int? prefill = null, IReadOnlyList<string>? engineOptions = null,
        TimeSpan? readyTimeout = null, TimeSpan? eventTimeout = null)
    {
        Context = context;
        _readyTimeout = readyTimeout ?? TimeSpan.FromSeconds(300);
        _eventTimeout = eventTimeout ?? TimeSpan.FromSeconds(300);

        var serveArgs = new List<string> { "serve", checkpoint, "--ctx", context.ToString() };
        if (conversationCacheMib is > 0) serveArgs.AddRange(["--conversation-cache-mib", conversationCacheMib.Value.ToString()]);
        if (prefill is not null) serveArgs.AddRange(["--prefill", prefill.Value.ToString()]);
        if (engineOptions is not null) serveArgs.AddRange(engineOptions);

        var environment = launch.Environment ?? FilteredEnvironment();
        _process = new EngineProcess(launch with { Environment = environment }, serveArgs);

        try
        {
            var ready = ReadEventBlocking(_readyTimeout);
            Ready = ReadyInfoParser.Parse(ready, context, EngineConstants.StopIds);
        }
        catch
        {
            _process.Dispose();
            throw;
        }
        _worker = Task.Run(WorkLoop);
    }

    private static IReadOnlyDictionary<string, string?> FilteredEnvironment()
    {
        var current = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            current[(string)entry.Key] = entry.Value as string;
        return EngineEnvironment.Filter(current).Kept;
    }

    private JsonElement ReadEventBlocking(TimeSpan timeout)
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

    public EngineJob Submit(IReadOnlyDictionary<string, object?> payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var limit = EngineLineBytes ?? EngineConstants.EngineLineBytes;
        if (json.Length + EngineConstants.LineWrapperBytes > limit)
            throw new RequestTooLargeException("The request is too large for the engine. Send a shorter prompt.");
        var job = new EngineJob { Payload = payload };
        if (_shutdown.IsCancellationRequested || Fatal is not null)
            throw new ProtocolError("The engine is not available. Check its stderr log.");
        _jobs.Writer.TryWrite(job);
        return job;
    }

    private async Task WorkLoop()
    {
        try
        {
            await foreach (var job in _jobs.Reader.ReadAllAsync(_shutdown.Token))
            {
                if (job.IsCancelled)
                {
                    job.Events.Writer.TryComplete();
                    continue;
                }
                if (Fatal is { } fatal)
                {
                    await DeliverTerminalAsync(job, ErrorEvent(fatal));
                    continue;
                }
                try
                {
                    await _process.WriteLineAsync(JsonSerializer.Serialize(job.Payload), _shutdown.Token);
                    await PumpJobAsync(job);
                }
                catch (Exception) when (_shutdown.IsCancellationRequested)
                {
                    job.Events.Writer.TryComplete();
                    return;
                }
                catch (Exception error)
                {
                    _fatal = "The engine request failed. Restart the server and check its stderr log.";
                    await DeliverTerminalAsync(job, ErrorEvent(error.Message));
                }
                finally
                {
                    job.Events.Writer.TryComplete();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private async Task PumpJobAsync(EngineJob job)
    {
        while (true)
        {
            JsonElement ev;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
            {
                cts.CancelAfter(_eventTimeout);
                try
                {
                    ev = await _process.Events.ReadAsync(cts.Token);
                }
                catch (ChannelClosedException)
                {
                    _fatal = _process.Fatal ?? "The engine stopped.";
                    await DeliverTerminalAsync(job, ErrorEvent(_fatal));
                    return;
                }
                catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
                {
                    _fatal = "The engine did not respond in time.";
                    await DeliverTerminalAsync(job, ErrorEvent(_fatal));
                    return;
                }
            }

            var kind = ev.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (kind is not ("token" or "done" or "error"))
            {
                _fatal = "The engine returned an unexpected event.";
                await DeliverTerminalAsync(job, ErrorEvent(_fatal));
                return;
            }
            if (kind == "error")
                ev = ErrorEvent(EngineMessages.EngineRejected); // RA-13: engine text is log-only

            await DeliverAsync(job, ev);
            if (kind != "token") return;
        }
    }

    private async Task DeliverAsync(EngineJob job, JsonElement ev)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token);
        cts.CancelAfter(EngineConstants.OutputTimeout);
        try
        {
            await job.Events.Writer.WriteAsync(ev, cts.Token);
        }
        catch (OperationCanceledException) when (!job.IsCancelled)
        {
            StopOutput(job); // RA-6: the consumer stalled; end its output so the engine is freed
        }
        catch (OperationCanceledException) when (job.IsCancelled)
        {
            // The consumer is gone (cancelled or timed out): drop the rest of this job's output. The worker
            // still drains the job to its terminal event, so the next request starts clean -- the resident
            // worker's rule in backend.py.
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task DeliverTerminalAsync(EngineJob job, JsonElement ev)
    {
        // A terminal event must reach the client even if its queue is full: drop the oldest if needed.
        while (!job.Events.Writer.TryWrite(ev))
        {
            if (job.Events.Reader.TryRead(out _)) continue;
            await Task.Delay(10);
            if (job.IsCancelled) break;
        }
        await Task.CompletedTask;
    }

    private void StopOutput(EngineJob job)
    {
        job.Cancel.Cancel();
        while (job.Events.Reader.TryRead(out _)) { }
        job.Events.Writer.TryWrite(ErrorEvent("The output consumer timed out. Retry the request."));
    }

    private static JsonElement ErrorEvent(string message)
    {
        using var doc = JsonDocument.Parse($"{{\"event\":\"error\",\"error\":{JsonSerializer.Serialize(message)}}}");
        return doc.RootElement.Clone();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _shutdown.Cancel();
        _jobs.Writer.TryComplete();
        _process.Dispose();
        try { _worker.Wait(TimeSpan.FromSeconds(10)); } catch { }
    }
}
