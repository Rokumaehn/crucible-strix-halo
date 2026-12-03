using Server.Model;

namespace Server.Http;

// Builds the OpenAI response bodies and streaming chunks (server/response.py, core: no tools, no
// thinking split, no metrics). Bodies are ordered dictionaries serialized as-is; OpenAI clients read
// by key, so insertion order is cosmetic.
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

    private static Dictionary<string, object?> Usage(CompletionResult result)
    {
        var usage = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["prompt_tokens"] = result.PromptTokens,
            ["completion_tokens"] = result.CompletionTokens,
            ["total_tokens"] = result.PromptTokens + result.CompletionTokens,
        };
        if (result.CachedTokens is { } cached)
            usage["prompt_tokens_details"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["cached_tokens"] = cached };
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
            choice["message"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["role"] = "assistant", ["content"] = result.Content };
        else
            choice["text"] = result.Content;
        if (request.ReturnTokenIds) choice["token_ids"] = result.Ids;

        var body = Base(id, created, model, request, stream: false);
        body["choices"] = new List<object> { choice };
        body["usage"] = Usage(result);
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

    public static Dictionary<string, object?> ContentChunk(string id, long created, string model, Request request, string text, int tokenId)
    {
        var choice = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = 0, ["finish_reason"] = null };
        if (request.Kind == "chat")
            choice["delta"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["content"] = text };
        else
            choice["text"] = text;
        if (request.ReturnTokenIds) choice["token_id"] = tokenId;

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
        body["usage"] = Usage(result);
        return body;
    }
}
