using System.Runtime.CompilerServices;
using System.Text.Json;
using Server.Engine;
using Server.Model;
using Server.Tokens;

namespace Server.Http;

public sealed record GeneratedDelta(string Text, int TokenId);

// One step of a running completion: a content delta (streaming) or the terminal result.
public readonly record struct GenUpdate(GeneratedDelta? Delta, CompletionResult? Done)
{
    public static GenUpdate Token(string text, int id) => new(new GeneratedDelta(text, id), null);
    public static GenUpdate Finish(CompletionResult result) => new(null, result);
}

// Drives one request through the serial engine: build the payload, submit, and turn the engine's
// token/done/error events into content deltas and a final result (server/http.py + response.py, core).
public sealed class GenerationDriver(SerialEngineBackend backend, ModelTokenizer tokenizer)
{
    public async IAsyncEnumerable<GenUpdate> StreamAsync(
        Request request, IReadOnlyList<int> ids, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var payload = EnginePayload.Build(request, ids, backend.Context, QwenIds.StopIds);
        var job = backend.Submit(payload);
        var accumulator = new CompletionAccumulator(tokenizer, request, ids.Count);
        try
        {
            await foreach (var ev in job.Events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var kind = ev.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                switch (kind)
                {
                    case "token":
                    {
                        var id = ev.GetProperty("id").GetInt32();
                        var delta = accumulator.OnToken(id);
                        if (delta.Length > 0 || request.ReturnTokenIds)
                            yield return GenUpdate.Token(delta, id);
                        break;
                    }
                    case "done":
                        yield return GenUpdate.Finish(accumulator.OnDone(ev));
                        yield break;
                    case "error":
                    {
                        var message = ev.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String
                            ? err.GetString() : null;
                        throw new ApiError(message ?? "The engine failed.", status: 500);
                    }
                }
            }
        }
        finally
        {
            job.Cancel.Cancel(); // the serial engine cannot be interrupted, but stop delivering to this consumer
        }
    }

    // Run to completion and return the final result (non-streaming). Token deltas are still produced
    // internally (the accumulator needs them) but not surfaced.
    public async Task<CompletionResult> CompleteAsync(Request request, IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        CompletionResult? result = null;
        await foreach (var update in StreamAsync(request, ids, ct).ConfigureAwait(false))
            if (update.Done is { } done) result = done;
        return result ?? throw new ApiError("The engine ended without a result.", status: 500);
    }
}
