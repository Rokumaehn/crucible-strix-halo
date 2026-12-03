using System.Text.Json;
using Server.Model;
using Server.Tokens;

namespace Server.Http;

public sealed record CompletionResult(
    string Content,
    IReadOnlyList<int> Ids,
    string FinishReason,
    string? StopReason,
    int PromptTokens,
    int CompletionTokens,
    int? CachedTokens);

// Accumulates a completion's tokens into text (core of server/response.py CompletionResponse, minus
// tools and the thinking split). Decodes each token incrementally (UTF-8 safe), skips the engine's
// end-of-turn IDs, and runs the client stop filter so a stop sequence never leaks. The finish reason
// is "stop" when a client stop string ended the reply, else the engine's reason.
public sealed class CompletionAccumulator(ModelTokenizer tokenizer, Request request, int promptCount)
{
    private readonly IncrementalDecoder _decoder = new(tokenizer.Tokenizer.Json);
    private readonly StopFilter _stop = new(request.Stop);
    private readonly HashSet<int> _stopIds = [.. QwenIds.StopIds];
    private readonly List<int> _ids = [];
    private string _text = "";

    public IReadOnlyList<int> Ids => _ids;

    // Feed one engine token; returns the content delta safe to emit ("" while a stop prefix is held).
    public string OnToken(int id)
    {
        _ids.Add(id);
        var raw = _stopIds.Contains(id) ? "" : _decoder.Step(id);
        var delta = _stop.Feed(raw);
        _text += delta;
        return delta;
    }

    public CompletionResult OnDone(JsonElement done)
    {
        _text += _stop.Feed(_decoder.Flush()) + _stop.Flush();
        var engineReason = done.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String
            ? reason.GetString() ?? "stop"
            : "stop";
        var finishReason = _stop.Stopped ? "stop" : engineReason;
        var stopReason = _stop.Stopped ? _stop.Matched : null;
        int? cached = done.TryGetProperty("cached_tokens", out var c) && c.TryGetInt32(out var cachedValue) ? cachedValue : null;
        return new CompletionResult(_text, _ids.ToArray(), finishReason, stopReason, promptCount, _ids.Count, cached);
    }
}
