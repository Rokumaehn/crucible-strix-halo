using Server.Model;

namespace Server.Http;

// Builds the OpenAI response bodies and streaming chunks (server/response.py, core: no structured output,
// no server-log metrics). Bodies are ordered dictionaries serialized as-is; OpenAI clients read by key, so
// insertion order is cosmetic.
public static class ResponseBuilder
{
    public static string NewId(string kind) => (kind == "chat" ? "chatcmpl-" : "cmpl-") + Guid.NewGuid().ToString("N");
    public static long Created() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static Dictionary<string, object?> Base(string id, long created, string model, Request request, bool stream)
    {
        var chat = request.Kind == "chat";
        var objectName = stream
            ? (chat ? "chat.completion.chunk" : "text_completion")
            : (chat ? "chat.completion" : "text_completion");
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["object"] = objectName,
            ["created"] = created,
            ["model"] = model,
            ["seed"] = request.Seed,
        };
    }

    private static Dictionary<string, object?> Usage(CompletionResult result, Request request)
    {
        var usage = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["prompt_tokens"] = result.PromptTokens,
            ["completion_tokens"] = result.CompletionTokens,
            ["total_tokens"] = result.PromptTokens + result.CompletionTokens,
        };
        if (result.CachedTokens is { } cached)
            usage["prompt_tokens_details"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["cached_tokens"] = cached };
        // response.py finish(): reasoning details when thinking ran, else the plan's skip marker.
        Dictionary<string, object?>? details = null;
        if (request.Kind == "chat" && request.EnableThinking)
        {
            details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reasoning_tokens"] = result.ReasoningTokens };
            if (result.Closed is { } closed)
            {
                details["reasoning_closed_at"] = closed.Tokens;
                details["reasoning_closed_by"] = closed.By;
            }
        }
        else if (request.ThinkingSkippedBy is { } skippedBy)
            details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reasoning_skipped_by"] = skippedBy };
        // The calls of the reasoning (calls_from_reasoning), then the end-of-turn tokens the guard kept
        // as text (http.keep_end_of_turn); either creates the details when thinking did not run.
        if (result.ToolCallFromReasoning is { } fromReasoning)
        {
            details ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            details["tool_call_from_reasoning"] = fromReasoning;
        }
        if (result.EndOfTurnKept > 0)
        {
            details ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            details["end_of_turn_kept"] = result.EndOfTurnKept;
        }
        if (details is not null) usage["completion_tokens_details"] = details;
        // response.py finish(): a reply whose output was not valid calls says so, with its fixed reason code.
        if (result.ToolFallback)
        {
            usage["tool_call_fallback"] = true;
            usage["tool_call_invalid"] = result.ToolInvalid;
        }
        return usage;
    }

    public static Dictionary<string, object?> NonStream(string id, long created, string model, Request request, CompletionResult result)
    {
        var choice = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["index"] = 0,
            ["finish_reason"] = result.FinishReason,
            ["stop_reason"] = result.StopReason,
        };
        if (request.Kind == "chat")
        {
            var message = new Dictionary<string, object?>(StringComparer.Ordinal) { ["role"] = "assistant", ["content"] = result.Content };
            // The stripped reasoning of a thinking turn; absent entirely when thinking is off.
            if (result.ReasoningContent is { } reasoning) message["reasoning_content"] = reasoning;
            // A reply that parsed as tool calls carries them beside its prose (which may be null).
            if (result.ToolCalls is { Count: > 0 } calls) message["tool_calls"] = calls;
            choice["message"] = message;
        }
        else
            choice["text"] = result.Content;
        if (request.ReturnTokenIds) choice["token_ids"] = result.Ids;

        var body = Base(id, created, model, request, stream: false);
        body["choices"] = new List<object> { choice };
        body["usage"] = Usage(result, request);
        return body;
    }

    public static Dictionary<string, object?> StartChunk(string id, long created, string model, Request request)
    {
        var body = Base(id, created, model, request, stream: true);
        body["choices"] = new List<object>
        {
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["index"] = 0,
                ["finish_reason"] = null,
                ["delta"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["role"] = "assistant", ["content"] = "" },
            },
        };
        return body;
    }

    public static Dictionary<string, object?> ContentChunk(string id, long created, string model, Request request, string text, int? tokenId)
    {
        var choice = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = 0, ["finish_reason"] = null };
        if (request.Kind == "chat")
            choice["delta"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["content"] = text };
        else
            choice["text"] = text;
        // The answer half of an end-tag token carries no second token ID (response.py token()).
        if (request.ReturnTokenIds && tokenId.HasValue) choice["token_id"] = tokenId.Value;

        var body = Base(id, created, model, request, stream: true);
        body["choices"] = new List<object> { choice };
        if (request.IncludeUsage) body["usage"] = null;
        return body;
    }

    // A streaming reasoning delta (response.py reasoning()): chat only - thinking is a chat control.
    public static Dictionary<string, object?> ReasoningChunk(string id, long created, string model, Request request, string text, int? tokenId)
    {
        var choice = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["index"] = 0,
            ["finish_reason"] = null,
            ["delta"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reasoning_content"] = text },
        };
        if (request.ReturnTokenIds && tokenId.HasValue) choice["token_id"] = tokenId.Value;

        var body = Base(id, created, model, request, stream: true);
        body["choices"] = new List<object> { choice };
        if (request.IncludeUsage) body["usage"] = null;
        return body;
    }

    // A streaming tool-call delta (response.py chunk()): one per piece the parser released, with no token ID.
    public static Dictionary<string, object?> ToolChunk(string id, long created, string model, Request request,
        Dictionary<string, object?> delta)
    {
        var choice = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["index"] = 0,
            ["finish_reason"] = null,
            ["delta"] = delta,
        };

        var body = Base(id, created, model, request, stream: true);
        body["choices"] = new List<object> { choice };
        if (request.IncludeUsage) body["usage"] = null;
        return body;
    }

    public static Dictionary<string, object?> FinishChunk(string id, long created, string model, Request request, CompletionResult result)
    {
        var choice = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["index"] = 0,
            ["finish_reason"] = result.FinishReason,
            ["stop_reason"] = result.StopReason,
        };
        if (request.Kind == "chat") choice["delta"] = new Dictionary<string, object?>();
        else choice["text"] = "";

        var body = Base(id, created, model, request, stream: true);
        body["choices"] = new List<object> { choice };
        if (request.IncludeUsage) body["usage"] = null;
        return body;
    }

    public static Dictionary<string, object?> UsageChunk(string id, long created, string model, Request request, CompletionResult result)
    {
        var body = Base(id, created, model, request, stream: true);
        body["choices"] = new List<object>();
        body["usage"] = Usage(result, request);
        return body;
    }
}
