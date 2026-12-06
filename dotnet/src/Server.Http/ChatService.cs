using System.Runtime.CompilerServices;
using System.Text.Json;
using Server.Model;
using Server.Thinking;
using Server.Tokens;

namespace Server.Http;

// The planned request and its prompt IDs, as the engine gets them (server/http.py Service.plan).
public sealed record Plan(Request Request, int[] Ids);

// Orchestrates one request: plan it (encode, fit, thinking-skip), drive the engine, and build the
// OpenAI response (core of server/http.py + response.py). ASP.NET-free so it is testable without a host.
public sealed class ChatService(ModelTokenizer tokenizer, GenerationDriver driver, string model,
    int minThinkingTokens = ThinkBudget.MinThinkingDefault, int? thinkingAnswerRoom = null, int? maxThinkingTokens = null)
{
    public string Model { get; } = model;

    // The model's native RoPE positions: every request at or below them is plain (server/rope.py).
    private const int RopeNativePositions = 262144;

    // Plan one request: encode the prompt, fit the count, and serve a thinking request whose answer-room
    // close limit is below --min-thinking-tokens with thinking off. The order matters: the decision needs
    // the final max_tokens, and the off prompt has another length, so a skip renders and fits again on the
    // off prompt. A skip happens only when both plans fit the context. Runs before any response bytes go
    // out, so a template or context error surfaces as a normal HTTP error (not a half-open stream).
    public Plan Prepare(Request request)
    {
        var ids = tokenizer.Encode(request);
        var fitted = Fit(request, ids.Length);
        if (SkipsThinking(fitted) && Fits(ids, fitted))
        {
            var off = fitted with { EnableThinking = false, ThinkingSkippedBy = ThinkBudget.SkippedBy };
            var offIds = tokenizer.Encode(off);
            var offFitted = Fit(off, offIds.Length);
            if (Fits(offIds, offFitted)) return new Plan(offFitted, offIds);
        }
        return new Plan(fitted, ids);
    }

    // --default-max-tokens max: a request with no count gets the room left in the context. (--clamp-max-tokens
    // and the rope reply reserve come with the serve flags.)
    private Request Fit(Request request, int promptCount)
    {
        if (!request.MaxTokensAll) return request;
        var room = Math.Max(1, MaxRoom(driver.Context, promptCount));
        return request with { MaxTokens = room, MaxTokensAll = false };
    }

    private static int MaxRoom(int context, int promptCount) =>
        context > RopeNativePositions && promptCount <= RopeNativePositions
            ? RopeNativePositions - promptCount + 1
            : context - promptCount + 1;

    private bool SkipsThinking(Request request)
    {
        if (request.Kind != "chat" || !request.EnableThinking) return false;
        var budget = request.ThinkingBudget ?? maxThinkingTokens;
        return ThinkBudget.SkipsThinking(request.MaxTokens, budget, thinkingAnswerRoom, minThinkingTokens);
    }

    // The backend's own context check (EnginePayload.Build), so a plan never turns a served request into a refusal.
    private bool Fits(int[] ids, Request request) =>
        ids.Length > 0 && ids.Length + request.MaxTokens - 1 <= driver.Context;

    // Where the server closes the think block of this request (after the clamp), or null (service.think_cap).
    private ThinkCap? ThinkCapFor(Request request)
    {
        if (request.Kind != "chat" || !request.EnableThinking) return null;
        var budget = request.ThinkingBudget ?? maxThinkingTokens;
        return ThinkBudget.Cap(request.MaxTokens, budget, thinkingAnswerRoom);
    }

    public async Task<Dictionary<string, object?>> CompleteAsync(Request request, int[] ids, CancellationToken ct = default)
    {
        var result = await driver.CompleteAsync(request, ids, ThinkCapFor(request), ct).ConfigureAwait(false);
        return ResponseBuilder.NonStream(ResponseBuilder.NewId(request.Kind), ResponseBuilder.Created(), Model, request, result);
    }

    // The SSE frames for a streaming request, each a complete "data: ...\n\n" line, ending with
    // "data: [DONE]\n\n". Per token the reasoning chunk goes out before the content chunk, and the tool-call
    // deltas of that token after it; the deltas that complete the calls precede the finish chunk.
    public async IAsyncEnumerable<string> StreamFramesAsync(Request request, int[] ids, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var id = ResponseBuilder.NewId(request.Kind);
        var created = ResponseBuilder.Created();
        CompletionResult? result = null;

        if (request.Kind == "chat")
            yield return Frame(ResponseBuilder.StartChunk(id, created, Model, request));

        await foreach (var update in driver.StreamAsync(request, ids, ThinkCapFor(request), ct).ConfigureAwait(false))
        {
            if (update.Delta is { } delta)
            {
                if (delta.Reasoning is { } reasoning)
                    yield return Frame(ResponseBuilder.ReasoningChunk(id, created, Model, request, reasoning, delta.ReasoningTokenId));
                if (delta.Content is { } content)
                    yield return Frame(ResponseBuilder.ContentChunk(id, created, Model, request, content, delta.ContentTokenId));
                // The tool pieces this token released go out after its content (response.py token()).
                if (delta.Tools is { Count: > 0 } tools)
                    foreach (var tool in tools)
                        yield return Frame(ResponseBuilder.ToolChunk(id, created, Model, request, tool));
            }
            else if (update.Done is { } done)
                result = done;
        }

        if (result is null) throw new ApiError("The engine ended without a result.", status: 500);
        // response.py finish_stream(): the deltas that complete the calls precede the chunk that ends the choice.
        if (result.ToolDeltas is { Count: > 0 } deltas)
            foreach (var delta in deltas)
                yield return Frame(ResponseBuilder.ToolChunk(id, created, Model, request, delta));
        yield return Frame(ResponseBuilder.FinishChunk(id, created, Model, request, result));
        if (request.IncludeUsage) yield return Frame(ResponseBuilder.UsageChunk(id, created, Model, request, result));
        yield return "data: [DONE]\n\n";
    }

    private static string Frame(Dictionary<string, object?> body) => "data: " + JsonSerializer.Serialize(body) + "\n\n";
}