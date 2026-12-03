using Server.Model;

namespace Server.Http;

// Builds the engine job line (the serial payload / batch open request) from a validated request and
// its prompt IDs. Mirrors server/backend.py EngineBackend.submit's payload: the core sampling and
// policy fields, plus lookup for speculative requests. Deferred: penalties, scoring, constraint,
// images, rope, ablation, cache/shared-prefix tokens.
public static class EnginePayload
{
    public const int LookupDepth = 7;
    public const int LookupMin = 8;

    public static Dictionary<string, object?> Build(Request request, IReadOnlyList<int> ids, int context, IReadOnlyList<int> stopIds)
    {
        if (ids.Count == 0)
            throw new ApiError("The prompt and requested output must fit the configured context.", "max_tokens", code: "context_length");
        if (ids.Count + request.MaxTokens - 1 > context)
            throw new ApiError(
                $"The prompt ({ids.Count} tokens) plus max_tokens ({request.MaxTokens}) exceeds the context window of {context} tokens.",
                "max_tokens", code: "context_length");

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ids"] = ids,
            ["max_tokens"] = request.MaxTokens,
            ["spec"] = request.Spec,
            ["stop_ids"] = stopIds,
            ["temperature"] = request.Temperature,
            ["top_k"] = request.TopK,
            ["top_p"] = request.TopP,
            ["min_p"] = request.MinP,
            ["seed"] = request.Seed,
            ["cache_control"] = request.CacheControl,
            ["cache_prefix_tokens"] = 0,
            ["draft_q"] = request.DraftQ,
            ["draft_head"] = request.DraftHead,
            ["mtp_prefix"] = request.MtpPrefix,
        };
        if (request.DraftAdapt is { } adapt) payload["draft_adapt"] = adapt;
        if (request.Spec > 0 && request.MaxTokens > 1)
        {
            payload["lookup"] = LookupDepth;
            payload["lookup_min"] = LookupMin;
        }
        return payload;
    }
}
