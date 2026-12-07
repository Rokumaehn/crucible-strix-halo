namespace Server.Model;

// Parse the checkpoint's typed XML-like calls into strict OpenAI tool calls (server/tool_output.py).
//
// Output that does not parse as valid calls under the request's tool policy is the answer text (design decision,
// Oct 6): an agent client then keeps its turn instead of an error after HTTP 200. The reason stays "stop" or
// "length". A complete, well-formed call that fails only a schema check goes out as a tool call (ToolCalls
// .UncheckedCodes): the client checks it against its own schema and tells the model the exact error.
public sealed class ToolOutput
{
    private readonly Request _request;
    private readonly Dictionary<string, object?> _definitions = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, object?>> _deltas = new();
    private readonly bool _whole;
    private ToolCallStream? _stream;
    private string _pending = "";
    private string _content = "";
    private string? _callsText;
    private int _checked;   // the length of calls_text at the last prose check (release)

    public ToolOutput(Request request, bool stream = false, bool whole = false)
    {
        _request = request;
        _whole = whole;
        foreach (var tool in request.Tools)
            if (tool is Dictionary<string, object?> t && t["function"] is Dictionary<string, object?> fn &&
                fn["name"] is string name)
                _definitions[name] = fn;
        if (stream) _stream = new ToolCallStream(request, _definitions, whole);
    }

    public string Content => _content;
    public string? CallsText => _callsText;
    public string Pending => _pending;
    public IReadOnlyDictionary<string, object?> Definitions => _definitions;
    public ToolCallStream? Stream => _stream;

    // whole_numbers on the arguments (--extend-tool-tails); the reasoning parser copies it (response.py).
    public bool Whole => _whole;

    // The output did not parse as valid calls and is returned as content, with its fixed reason code.
    public bool Fallback { get; private set; }
    public string? Invalid { get; private set; }

    // Reason codes of calls that went out with a schema-only failure.
    public List<string> Unchecked { get; } = new();

    // True while the parser reads the free text of the call grammar (an invoke block before the first call), and
    // after the parse when a call came from that text: a fault there is not a grammar fault.
    public bool FreeText { get; private set; }
    public int FreeCalls { get; private set; }

    // True inside a call block that the model has not closed yet. This walks the structure of parse_calls
    // (tool_frame.call_end): the start tag inside an argument value does not open a block, and the end tag inside a
    // strict argument does not close one. After a call, only a call start counts (the call grammar takes no other
    // text there). http.py keeps an end-of-turn token as text while this is true.
    public bool OpenCall()
    {
        var text = _callsText;
        if (text is null) return false;
        var pos = 0;
        var free = true;
        while (true)
        {
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
            if (pos == text.Length) return false;
            if (text.AsSpan(pos).StartsWith(ToolFrame.Start, StringComparison.Ordinal))
            {
                var end = ToolFrame.CallEnd(text, pos, _definitions, new WorkBudget());
                if (end == ToolFrame.Open) return true;
                pos = end + ToolFrame.End.Length;
                free = false;
                continue;
            }
            if (free && text.AsSpan(pos).StartsWith(ToolInvoke.Start, StringComparison.Ordinal))
            {
                var end = ToolInvoke.BlockEnd(text, pos, _definitions, new WorkBudget());
                if (end is null || end == ToolFrame.Open || end == ToolInvoke.Broken) return end == ToolFrame.Open;
                pos = end.Value + ToolInvoke.End.Length;
                continue;
            }
            // Between calls: text that is not a start tag may still be a partial start tag.
            return text[pos..].StartsWith(ToolFrame.Start, StringComparison.Ordinal) ||
                (free && text[pos..].StartsWith(ToolInvoke.Start, StringComparison.Ordinal));
        }
    }

    // Tool-call deltas that are ready to send now (stream mode).
    public List<Dictionary<string, object?>> TakeDeltas()
    {
        var deltas = new List<Dictionary<string, object?>>(_deltas);
        _deltas.Clear();
        return deltas;
    }

    // The stream reads the checkpoint form only. Calls in the invoke form go out whole when the output ends.
    private void Advance()
    {
        if (_stream is not null && _callsText is not null && !_callsText.StartsWith(ToolInvoke.Start, StringComparison.Ordinal))
            _deltas.AddRange(_stream.Advance(_callsText));
    }

    // True when text starts with a call start tag that cannot open a call: the next text that is not white space
    // cannot start the function tag. Only with no grammar armed: the call grammar writes the function tag after the
    // start tag. A start tag that the output ends on, or cuts in the function tag, is not prose. The JSON form
    // (`{` next) is a malformed call: it keeps the content fallback and its reason code.
    private bool ProseStart(string text)
    {
        // The structured-output grammar check (request.constraint) arrives with structured output; until then no
        // request carries one, so the clause is always false.
        if (!text.StartsWith(ToolFrame.Start, StringComparison.Ordinal)) return false;
        var pos = ToolFrame.Start.Length + Whitespace.Match(text, ToolFrame.Start.Length).Length;
        if (pos == text.Length || text.AsSpan(pos).StartsWith('{') ||
            text.AsSpan(pos).StartsWith(ToolCalls.FunctionOpen, StringComparison.Ordinal)) return false;
        return !(text.Length - pos < ToolCalls.FunctionOpen.Length &&
                 ToolCalls.FunctionOpen.StartsWith(text[pos..], StringComparison.Ordinal));
    }

    // Content: prose at the start of calls_text that names the invoke tag but is not a block
    // (tool_invoke.block_end), or that names a call start tag but opens no call (prose_start). The search for the
    // first call goes on after it. A check of invoke prose reads the whole text, so a long open block is checked
    // again only when its length doubles. final: the output has ended (check now).
    private string Release(bool final = false)
    {
        var released = "";
        while (_callsText is not null)
        {
            var text = _callsText;
            if (ProseStart(text))
            {
                if (_stream is not null)
                    // The stream read only the start tag and white space (feed releases before advance): no delta.
                    _stream = new ToolCallStream(_request, _definitions, _whole);
            }
            else if (!text.StartsWith(ToolInvoke.Start, StringComparison.Ordinal)) break;
            else
            {
                if (!final && ToolCalls.Recheck < text.Length && text.Length < 2 * _checked) break;
                _checked = text.Length;
                if (ToolInvoke.BlockEnd(text, 0, _definitions, new WorkBudget(), final) is not null) break;
            }
            var marker = ToolCalls.FirstStart(text, 1);
            if (marker < 0)
            {
                var keep = ToolCalls.Held(text);
                marker = text.Length - keep;
                _callsText = null;
                _pending = text[marker..];
            }
            else _callsText = text[marker..];
            released += text[..marker];
            _checked = 0;
        }
        return released;
    }

    public string Feed(string text)
    {
        string delta;
        if (_callsText is not null)
        {
            _callsText += text;
            delta = "";
        }
        else
        {
            var combined = _pending + text;
            var marker = ToolCalls.FirstStart(combined);
            if (marker < 0)
            {
                var keep = ToolCalls.Held(combined);
                _content += combined[..(combined.Length - keep)];
                _pending = combined[(combined.Length - keep)..];
                return combined[..(combined.Length - keep)];
            }
            delta = combined[..marker];
            _callsText = combined[marker..];
            _pending = "";
        }
        delta += Release();
        if (_callsText is not null) Advance();
        _content += delta;
        return delta;
    }

    // The message, its tool-call deltas and the finish reason.
    public FinishResult Finish(string reason)
    {
        var text = _content + (_callsText ?? "") + _pending;
        List<Dictionary<string, object?>> calls;
        List<Dictionary<string, object?>> deltas;
        try
        {
            calls = CheckedCalls();
            (calls, deltas) = Streamed(calls);
        }
        catch (ApiError error) when (error.Status == 502)
        {
            Fallback = true;
            Invalid = error.Code ?? "malformed";
            // Deltas of a call already went out. With finish "stop" a client such as Pi repairs and runs the partial
            // call, so the reason is "length": clients do not run a call that a length stop cut (design decision, Oct 7).
            var started = _stream is not null && _stream.Calls.Count > 0;
            return new FinishResult(AssistantMessage(text, null), [], started ? "length" : reason);
        }
        object? content = _content.Length > 0 ? _content : (calls.Count > 0 ? null : "");
        return new FinishResult(AssistantMessage(content, calls), deltas, calls.Count > 0 ? "tool_calls" : reason);
    }

    // The calls with their streamed ids, and the deltas that complete them.
    private (List<Dictionary<string, object?>> Calls, List<Dictionary<string, object?>> Deltas) Streamed(
        List<Dictionary<string, object?>> calls)
    {
        var sent = _stream?.Calls ?? new List<Dictionary<string, object?>>();
        var deltas = TakeDeltas();
        if (sent.Count > calls.Count) throw ToolCalls.Malformed("the streamed calls differ from the output.", "stream_mismatch");
        var result = new List<Dictionary<string, object?>>();
        for (var index = 0; index < calls.Count; index++)
        {
            var call = calls[index];
            if (index >= sent.Count)
            {
                result.Add(call);
                deltas.Add(Delta(index, With(call, "index", (long)index)));
                continue;
            }
            var arguments = (string)((Dictionary<string, object?>)call["function"]!)["arguments"]!;
            var name = (string)sent[index]["name"]!;
            var already = (string)sent[index]["sent"]!;
            if (name != ((Dictionary<string, object?>)call["function"]!)["name"] as string ||
                !arguments.StartsWith(already, StringComparison.Ordinal))
                throw ToolCalls.Malformed("the streamed calls differ from the output.", "stream_mismatch");
            result.Add(With(call, "id", sent[index]["id"]));
            if (arguments.Length > already.Length)
                deltas.Add(Delta(index, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["function"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["arguments"] = arguments[already.Length..],
                    },
                }));
        }
        return (result, deltas);
    }

    // The calls under the request's tool policy (tool_choice, parallel_tool_calls), with the free-text
    // accounting. response.py calls_from_reasoning reads a reasoning text through this.
    public List<Dictionary<string, object?>> CheckedCalls()
    {
        List<Dictionary<string, object?>> calls;
        try
        {
            calls = ParseCalls();
        }
        catch (Exception error) when (error is ValueError or InvalidCastException or FormatException or OverflowException)
        {
            throw ToolCalls.Malformed("invalid JSON value or parameter schema.", "parameter_json");
        }
        FreeText = FreeCalls > 0;   // a policy fault below counts the calls from the free text
        var choice = _request.ToolChoice;
        if (calls.Count > 0 && choice is "none") throw ToolCalls.Malformed("tool_choice none forbids calls.", "tool_choice");
        if (calls.Count == 0 && (choice is "required" || choice is Dictionary<string, object?>))
            throw ToolCalls.Malformed("the required tool call is missing.", "tool_choice");
        if (choice is Dictionary<string, object?> cd && cd["function"] is Dictionary<string, object?> cf &&
            calls.Any(c => ((Dictionary<string, object?>)c["function"]!)["name"] as string != cf["name"] as string))
            throw ToolCalls.Malformed("the model did not use the selected function.", "tool_choice");
        if (!_request.ParallelToolCalls && calls.Count > 1)
            throw ToolCalls.Malformed("parallel_tool_calls false permits one call only.", "parallel_calls");
        return calls;
    }

    private List<Dictionary<string, object?>> ParseCalls()
    {
        _content += Release(final: true);
        if (_callsText is null)
        {
            if (_pending.Length > 0 && _pending.StartsWith("<" + "tool", StringComparison.Ordinal))
                throw ToolCalls.Malformed("the tool-call start tag is incomplete.", "incomplete_call");
            _content += _pending;
            _pending = "";
            return [];
        }
        var calls = new List<Dictionary<string, object?>>();
        var remaining = _callsText;
        // Only the auto grammar has free text before its calls; required and named start with a call start tag.
        FreeText = remaining.StartsWith(ToolInvoke.Start, StringComparison.Ordinal) && _request.ToolChoice is "auto";
        var budget = new WorkBudget();
        while (!string.IsNullOrWhiteSpace(remaining))
        {
            remaining = remaining.TrimStart();
            if (remaining.StartsWith(ToolFrame.Start, StringComparison.Ordinal))
            {
                FreeText = false;
                var end = ToolFrame.CallEnd(remaining, 0, _definitions, budget);
                if (end == ToolFrame.Open) throw ToolCalls.Malformed("the tool-call end tag is missing.", "incomplete_call");
                calls.Add(ToolCalls.ParseFunction(remaining[ToolFrame.Start.Length..end], _definitions, budget, Unchecked,
                    whole: _whole));
                remaining = remaining[(end + ToolFrame.End.Length)..];
            }
            else if (remaining.StartsWith(ToolInvoke.Start, StringComparison.Ordinal))
            {
                var end = ToolInvoke.BlockEnd(remaining, 0, _definitions, budget, final: true);
                if (end is null) throw ToolCalls.Malformed("unexpected suffix after a tool call.", "unexpected_text");
                if (end == ToolInvoke.Broken) throw ToolCalls.Malformed("the invoke block is malformed or cut.", "parameter_tag");
                var stop = end.Value + ToolInvoke.End.Length;
                calls.Add(ToolCalls.ParseFunction(remaining[..stop], _definitions, budget, Unchecked,
                    ToolInvoke.InvokeForm, _whole));
                if (FreeText) FreeCalls++;
                remaining = remaining[stop..];
            }
            else throw ToolCalls.Malformed("unexpected suffix after a tool call.", "unexpected_text");
            if (calls.Count > 128) throw ToolCalls.Malformed("at most 128 calls are supported.", "too_many_calls");
        }
        return calls;
    }

    private static Dictionary<string, object?> AssistantMessage(object? content, List<Dictionary<string, object?>>? calls)
    {
        var message = new Dictionary<string, object?>(StringComparer.Ordinal) { ["role"] = "assistant", ["content"] = content };
        if (calls is { Count: > 0 }) message["tool_calls"] = new List<object?>(calls);
        return message;
    }

    private static Dictionary<string, object?> Delta(int index, Dictionary<string, object?> entry) =>
        new(StringComparer.Ordinal) { ["tool_calls"] = new List<object?> { entry } };

    private static Dictionary<string, object?> With(Dictionary<string, object?> call, string key, object? value)
    {
        var merged = new Dictionary<string, object?>(call, StringComparer.Ordinal);
        merged[key] = value;
        return merged;
    }

    private static readonly System.Text.RegularExpressions.Regex Whitespace =
        new(@"\s*", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

// The message, its tool-call deltas and the finish reason of a finished output.
public sealed record FinishResult(Dictionary<string, object?> Message, List<Dictionary<string, object?>> Deltas, string Reason);