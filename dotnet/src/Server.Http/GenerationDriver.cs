using System.Runtime.CompilerServices;
using System.Text.Json;
using Server.Engine;
using Server.Model;
using Server.Thinking;
using Server.Tokens;

namespace Server.Http;

// One step of a running completion: what to emit for this token (reasoning and/or content deltas, each
// already gated by the accumulator, plus any tool-call deltas the parser released) or the terminal result.
// A null piece emits no chunk. Tool deltas carry no token ID (response.py token()).
public sealed record GenDelta(string? Reasoning, string? Content, int? ReasoningTokenId, int? ContentTokenId,
    IReadOnlyList<Dictionary<string, object?>>? Tools = null);

public readonly record struct GenUpdate(GenDelta? Delta, CompletionResult? Done)
{
    public static GenUpdate Token(GenDelta delta) => new(delta, null);
    public static GenUpdate ReasoningTail(string text) => new(new GenDelta(text, null, null, null), null);
    public static GenUpdate ContentTail(string text) => new(new GenDelta(null, text, null, null), null);
    public static GenUpdate Finish(CompletionResult result) => new(null, result);
}

// Drives one request through the serial engine: build the payload, submit, and turn the engine's
// token/done/error events into pipeline updates (server/http.py Handler.complete, core loop). A capped
// thinking reply may run two jobs: the first is bounded at the cap (its max_tokens), then close_thinking
// force-closes the block and a continuation resumes the answer, or resume_bounded picks the reply up when
// the model closed its own block before the cap.
public sealed class GenerationDriver(SerialEngineBackend backend, ModelTokenizer tokenizer)
{
    public int Context => backend.Context;

    public async IAsyncEnumerable<GenUpdate> StreamAsync(
        Request request, IReadOnlyList<int> ids, ThinkCap? cap, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var payload = EnginePayload.Build(request, ids, backend.Context, QwenIds.StopIds);
        // The serial worker bounds a capped job by sending the cap as the engine's max_tokens (it cannot
        // cancel mid-job); bounded_at is where resume_bounded picks the reply up again (backend.py submit).
        int? boundedAt = null;
        if (cap is { } c && c.Tokens > 0 && c.Tokens < request.MaxTokens)
        {
            payload["max_tokens"] = c.Tokens;
            boundedAt = c.Tokens;
        }
        var job = backend.Submit(payload);
        var accumulator = new CompletionAccumulator(tokenizer, request, ids.Count);
        var firstId = 0;
        try
        {
            while (true)
            {
                JsonElement terminal = default;
                var haveTerminal = false;
                var switched = false;
                await foreach (var ev in job.Events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    var kind = ev.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    switch (kind)
                    {
                        case "token":
                        {
                            var id = ev.GetProperty("id").GetInt32();
                            if (accumulator.OnToken(id) is { } delta)
                                yield return GenUpdate.Token(delta);
                            if (accumulator.Stopped)
                            {
                                // The kept text matched the client's stop string: end here, as without the cap
                                // (end_stopped). The engine keeps generating; the worker drains the abandoned job.
                                terminal = DoneEvent("stop");
                                haveTerminal = true;
                            }
                            else if (cap is not null && accumulator.Thinking && accumulator.Ids.Count == cap.Value.Tokens)
                            {
                                // Force-close at the cap: the close text goes through the same pipeline, then a
                                // continuation job resumes the answer (close_thinking).
                                foreach (var d in CloseThinking(request, accumulator, cap.Value))
                                    yield return GenUpdate.Token(d);
                                if (request.MaxTokens - accumulator.Ids.Count < 1)
                                {
                                    // No room left: the reply ends at the truncated close, as "length".
                                    terminal = DoneEvent("length");
                                    haveTerminal = true;
                                }
                                else
                                {
                                    job = SubmitContinuation(request, ids, accumulator,
                                        request.MaxTokens - accumulator.Ids.Count, canonical: true);
                                    switched = true;
                                }
                            }
                            break;
                        }
                        case "done":
                            terminal = ev;
                            haveTerminal = true;
                            break;
                        case "error":
                        {
                            var message = ev.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String
                                ? err.GetString() : null;
                            throw new ApiError(message ?? "The engine failed.", status: 500);
                        }
                    }
                    if (haveTerminal || switched) break;
                }
                if (switched)
                {
                    firstId = accumulator.Ids.Count;
                    continue;
                }
                if (!haveTerminal)
                    yield break; // the channel ended without a terminal event; the caller reports it
                // resume_bounded: the model closed its own think block before the cap and the job ran out at it.
                var resumed = ResumeBounded(request, ids, accumulator, boundedAt, firstId, terminal);
                if (resumed is not null)
                {
                    job = resumed;
                    firstId = accumulator.Ids.Count;
                    continue;
                }
                var result = accumulator.OnDone(terminal, omitCached: firstId != 0);
                // response.py finish(): held reasoning and unstreamed answer text go out before the
                // finish chunk (the tail emissions carry no token IDs).
                if (request.Stream && result.ReasoningTail.Length > 0)
                    yield return GenUpdate.ReasoningTail(result.ReasoningTail);
                if (request.Stream && result.ContentTail.Length > 0)
                    yield return GenUpdate.ContentTail(result.ContentTail);
                yield return GenUpdate.Finish(result);
                yield break;
            }
        }
        finally
        {
            job.Cancel.Cancel(); // the serial engine cannot be interrupted, but stop delivering to this consumer
        }
    }

    // Run to completion and return the final result (non-streaming). Token deltas are still produced
    // internally (the accumulator needs them) but not surfaced.
    public async Task<CompletionResult> CompleteAsync(Request request, IReadOnlyList<int> ids, ThinkCap? cap,
        CancellationToken ct = default)
    {
        CompletionResult? result = null;
        await foreach (var update in StreamAsync(request, ids, cap, ct).ConfigureAwait(false))
            if (update.Done is { } done) result = done;
        return result ?? throw new ApiError("The engine ended without a result.", status: 500);
    }

    // Force the close text after cap.tokens generated tokens, then continue on a new engine job
    // (http.py close_thinking). The close counts against max_tokens; usage names a close only when the
    // whole close text was written. Yields what the close emits (empty when streaming is off).
    private IEnumerable<GenDelta> CloseThinking(Request request, CompletionAccumulator accumulator, ThinkCap cap)
    {
        var close = tokenizer.ThinkCloseIds();
        var written = close.Take(Math.Max(0, request.MaxTokens - accumulator.Ids.Count)).ToList();
        foreach (var id in written)
            if (accumulator.OnToken(id) is { } delta)
                yield return delta;
        if (written.Count == close.Count)
            accumulator.MarkClosed(cap);
    }

    // The continuation job: `room` tokens from the prompt and the output so far (continuation_request).
    // With canonical, a closed block prefills the reasoning as the client's next prompt renders it, so the
    // replay tail matches it; a longer form could pass the context that the clamp left, so it keeps the
    // generated IDs (close_thinking). resume_bounded never prefills canonically: the model wrote its own close.
    private EngineJob SubmitContinuation(Request request, IReadOnlyList<int> promptIds, CompletionAccumulator accumulator,
        int room, bool canonical)
    {
        var continuation = promptIds.Concat(accumulator.Ids).ToArray();
        if (canonical && accumulator.Closed is not null)
        {
            var rendered = promptIds.Concat(tokenizer.ClosedThinkIds(accumulator.Splitter.Reasoning, accumulator.Ids)).ToArray();
            if (rendered.Length <= continuation.Length) continuation = rendered;
        }
        var follow = request with { MaxTokens = room, MaxTokensAll = false };
        return backend.Submit(EnginePayload.Build(follow, continuation, backend.Context, QwenIds.StopIds));
    }

    // The serial worker stops a first job at the think cap (bounded_at). If the model closed its own think
    // block before the cap, the answer goes on in a new job from the prompt and the output so far. Returns
    // the new job, or null when the reply ends here (http.py resume_bounded).
    private EngineJob? ResumeBounded(Request request, IReadOnlyList<int> promptIds, CompletionAccumulator accumulator,
        int? boundedAt, int firstId, JsonElement terminal)
    {
        var room = request.MaxTokens - accumulator.Ids.Count;
        // bounded_at counts the job's own tokens; a guard continuation starts at first_id.
        if (boundedAt is null || firstId + boundedAt.Value != accumulator.Ids.Count || room < 1 ||
            accumulator.Thinking || FinishReasonOf(terminal) != "length")
            return null;
        return SubmitContinuation(request, promptIds, accumulator, room, canonical: false);
    }

    private static string FinishReasonOf(JsonElement ev) =>
        ev.TryGetProperty("finish_reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "stop" : "stop";

    private static JsonElement DoneEvent(string reason)
    {
        using var doc = JsonDocument.Parse($$"""{"event":"done","finish_reason":"{{reason}}"}""");
        return doc.RootElement.Clone();
    }
}