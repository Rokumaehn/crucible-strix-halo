using System.Text.Json;
using Server.Model;
using Server.Thinking;
using Server.Tokens;

namespace Server.Http;

public sealed record CompletionResult(
    string? Content,
    IReadOnlyList<int> Ids,
    string FinishReason,
    string? StopReason,
    int PromptTokens,
    int CompletionTokens,
    int? CachedTokens,
    // message.reasoning_content (stripped); null when thinking is off.
    string? ReasoningContent,
    // usage completion_tokens_details.reasoning_tokens: tokens charged to the reasoning block.
    int ReasoningTokens,
    // The ThinkCap when the server closed the think block (step 3); null otherwise.
    ThinkCap? Closed,
    // Held reasoning released at done: streamed before the finish chunk.
    string ReasoningTail,
    // Answer text not yet streamed (stop-filter hold-back released at done). With tools this indexes into the
    // parsed content, which is what the stream showed.
    string ContentTail,
    // The assistant tool calls of a chat reply that parsed as calls; null when the request carried no tools.
    IReadOnlyList<object?>? ToolCalls = null,
    // The streaming deltas that complete those calls, sent before the finish chunk (response.py finish_stream).
    IReadOnlyList<Dictionary<string, object?>>? ToolDeltas = null,
    // usage.tool_call_fallback / tool_call_invalid: the output did not parse as valid calls and went out as text.
    bool ToolFallback = false,
    string? ToolInvalid = null,
    // Reason codes of calls that went out with a schema-only failure (ToolCalls.UncheckedCodes).
    IReadOnlyList<string>? ToolUnchecked = null,
    // usage completion_tokens_details.end_of_turn_kept: end-of-turn tokens the guard wrote as text.
    int EndOfTurnKept = 0,
    // usage completion_tokens_details.tool_call_from_reasoning: calls the reply makes from its reasoning
    // (response.py calls_from_reasoning); null when the reply made none that way.
    int? ToolCallFromReasoning = null);

// Accumulates a completion through the full output pipeline (core of server/response.py
// CompletionResponse): incremental decode -> ThinkSplitter -> client stop filter. The order is a hard
// constraint: a stop string inside reasoning must not cut, and reasoning is never stop-filtered. The
// end-tag token is charged to reasoning and its answer half carries no second token ID. Stream and
// non-stream share this pipeline; only emission is gated (response.py content()/reasoning()).
public sealed class CompletionAccumulator(ModelTokenizer tokenizer, Request request, int promptCount)
{
    private readonly IncrementalDecoder _decoder = new(tokenizer.Tokenizer.Json);
    private readonly ThinkSplitter _splitter = new(request.Kind == "chat" && request.EnableThinking,
        endId: tokenizer.ThinkEndId);
    private readonly StopFilter _stop = new(request.Stop);
    private readonly HashSet<int> _stopIds = [.. QwenIds.StopIds];
    // The tool parser of a chat reply that offered tools (response.py __init__). It reads the answer the stop
    // filter kept, so its content is what the stream shows; without it the raw answer is the content.
    private readonly ToolOutput? _tools = request.Kind == "chat" && request.Tools.Count > 0
        ? new ToolOutput(request, request.Stream)
        : null;
    private readonly List<int> _ids = [];
    private string _text = "";
    private string _rawText = "";
    private int _reasoningTokens;
    private int _displayed;
    // End-of-turn guard state (http.py keep_end_of_turn): how many end-of-turn tokens were written as
    // text in each place, the output count after the last kept text, and the reasoning whose calls the
    // reply makes (response.py calls_from_reasoning).
    private int _keptReasoning;
    private int _keptToolCall;

    public IReadOnlyList<int> Ids => _ids;

    // The tool parser of this reply (null without tools): the guard asks it whether a call is open.
    public ToolOutput? Tools => _tools;

    // The reasoning text whose calls the reply makes; set by CallsFromReasoning, read by OnDone.
    public string? ReasoningCalls { get; private set; }

    // len(ids) after the last kept text (http.py end_of_turn_at).
    public int? EndOfTurnAt { get; private set; }

    public int EndOfTurnKeptTotal => _keptReasoning + _keptToolCall;

    public int KeptFor(string where) => where == "reasoning" ? _keptReasoning : _keptToolCall;

    // Record one kept end-of-turn token (http.py keep_end_of_turn, after the text went through token()).
    public void NoteEndOfTurnKept(string where)
    {
        if (where == "reasoning") _keptReasoning++;
        else _keptToolCall++;
        EndOfTurnAt = _ids.Count;
    }

    // True while the reasoning block is open (the driver captures this around OnToken for the think cap).
    public bool Thinking => _splitter.Thinking;

    public ThinkSplitter Splitter => _splitter;

    // The kept text matched the client's stop string: the reply ends here (response.py end_stopped).
    public bool Stopped => _stop.Stopped;

    private ThinkCap? _closed;

    // The ThinkCap when the server force-closed the block (close_thinking); usage names a close only then.
    public ThinkCap? Closed => _closed;

    public void MarkClosed(ThinkCap cap) => _closed = cap;

    // Feed one engine token; returns what to emit for it (a null piece is gated out), or null when
    // nothing emits. Mirrors response.py token(): decode, split, charge, then stop-filter the answer.
    public GenDelta? OnToken(int id)
    {
        _ids.Add(id);
        var raw = _stopIds.Contains(id) ? "" : _decoder.Step(id);
        _rawText += raw;
        var thinking = _splitter.Thinking;
        var (reasoning, answer) = _splitter.Feed(raw, id);
        string? reasoningOut = null;
        int? reasoningToken = null;
        if (thinking)
        {
            // The token belongs to the reasoning; any answer text after the end tag carries no second token ID.
            _reasoningTokens++;
            reasoningToken = id;
            if (request.Stream && (reasoning.Length > 0 || request.ReturnTokenIds))
                reasoningOut = reasoning;
        }
        var delta = _stop.Feed(answer);
        _text += delta;
        // The tool parser holds back the text of a call it has not closed yet; only what it releases is shown.
        var shown = _tools?.Feed(delta) ?? delta;
        int? contentToken = thinking ? null : id;
        string? contentOut = null;
        if (request.Stream && (shown.Length > 0 || (contentToken.HasValue && request.ReturnTokenIds)))
        {
            contentOut = shown;
            _displayed += shown.Length;
        }
        var tools = _tools?.TakeDeltas();
        return reasoningOut is null && contentOut is null && tools is not { Count: > 0 }
            ? null
            : new GenDelta(reasoningOut, contentOut, reasoningToken, contentToken, tools);
    }

    // response.py calls_from_reasoning (the end-of-turn guard): the model ends its turn inside its
    // reasoning - if that reasoning parses as text and then complete calls under the request's tool
    // policy, the reply makes those calls. The call text stays in reasoning_content, where the stream
    // sent it. Returns True when OnDone makes the calls. The rule also reads the reasoning when the
    // turn ends right after the end tag with an answer of whitespace only; an answer with text keeps
    // them as reasoning text.
    public bool CallsFromReasoning()
    {
        if (_tools is null) return false;
        string text;
        if (_splitter.Thinking)
            text = _splitter.Reasoning + _splitter.Pending;
        else if (_splitter.Enabled && string.IsNullOrWhiteSpace(_splitter.Answer))
            text = _splitter.Reasoning;
        else
            return false;
        try
        {
            var parser = ReasoningParser(text);
            var calls = parser.CheckedCalls();
            if (calls.Count > 0) ReasoningCalls = text;
            return calls.Count > 0;
        }
        catch (ApiError error) when (error.Status == 502)
        {
            return false;
        }
    }

    // The class of the answer parser, with no grammar armed: prose that names a call start tag there is
    // prose (ToolOutput.ProseStart). response.py reasoning_parser.
    private ToolOutput ReasoningParser(string text)
    {
        var parser = new ToolOutput(request, stream: false, whole: _tools!.Whole);
        parser.Feed(text);
        return parser;
    }

    // Finish the reply from the terminal event. omitCached drops cached_tokens: a continuation restores the
    // snapshot the first job wrote, so its count says nothing about the client's prompt (http.py opened_count).
    public CompletionResult OnDone(JsonElement done, bool omitCached = false)
    {
        // response.py finish(): the full decode must extend the incremental output; the remainder goes
        // through the same split, then the stop filter releases its hold.
        var decoded = tokenizer.Tokenizer.Decode(_ids.Where(id => !_stopIds.Contains(id)));
        if (!decoded.StartsWith(_rawText, StringComparison.Ordinal))
            throw new ApiError("The incremental tokenizer output is inconsistent.", status: 500);
        var (reasoning, answer) = _splitter.Feed(decoded[_rawText.Length..]);
        var (held, _) = _splitter.Flush();
        var tail = _stop.Feed(answer) + _stop.Flush();
        _text += tail;
        var engineReason = done.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String
            ? reason.GetString() ?? "stop"
            : "stop";
        var finishReason = _stop.Stopped ? "stop" : engineReason;
        var stopReason = _stop.Stopped ? _stop.Matched : null;
        int? cached = !omitCached && done.TryGetProperty("cached_tokens", out var c) && c.TryGetInt32(out var cachedValue)
            ? cachedValue
            : null;

        // response.py finish(): with a tool parser the reply is whatever it parsed - calls plus the prose around
        // them, or all of it as text when the output was not valid calls (its fallback). The reason it returns
        // wins: "tool_calls" for a reply that made calls, "length" for a partial call a stream already started.
        string? content = _text;
        IReadOnlyList<object?>? calls = null;
        IReadOnlyList<Dictionary<string, object?>> deltas = [];
        var fallback = false;
        string? invalid = null;
        IReadOnlyList<string> uncheckedCodes = [];
        int? toolCallFromReasoning = null;
        if (ReasoningCalls is { } reasoningCalls && _tools is not null)
        {
            // The calls of the reasoning (calls_from_reasoning); its text is not the answer. The fresh
            // parser replaces the answer one, so the fallback/unchecked state below is its own.
            var parser = ReasoningParser(reasoningCalls);
            var finished = parser.Finish(finishReason);
            content = null;
            calls = finished.Message.GetValueOrDefault("tool_calls") as List<object?>;
            deltas = finished.Deltas;
            finishReason = finished.Reason;
            fallback = parser.Fallback;
            invalid = parser.Invalid;
            uncheckedCodes = parser.Unchecked;
            toolCallFromReasoning = calls?.Count ?? 0;
        }
        else if (_tools is not null)
        {
            _tools.Feed(tail);
            var finished = _tools.Finish(finishReason);
            content = finished.Message.GetValueOrDefault("content") as string ?? "";
            // AssistantMessage stores the calls as a List<object?>, the convention form the reply body is built from.
            calls = finished.Message.GetValueOrDefault("tool_calls") as List<object?>;
            deltas = finished.Deltas;
            finishReason = finished.Reason;
            fallback = _tools.Fallback;
            invalid = _tools.Invalid;
            uncheckedCodes = _tools.Unchecked;
        }
        var contentTail = content is not null && _displayed < content.Length ? content[_displayed..] : "";
        return new CompletionResult(content, _ids.ToArray(), finishReason, stopReason, promptCount, _ids.Count, cached,
            _splitter.Enabled ? _splitter.Reasoning.Trim() : null, _reasoningTokens, _closed, reasoning + held,
            contentTail, calls, deltas, fallback, invalid, uncheckedCodes, EndOfTurnKeptTotal, toolCallFromReasoning);
    }
}