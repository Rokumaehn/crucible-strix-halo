namespace Server.Model;

// The stream found a problem in what the model wrote: it sends nothing more, and ToolOutput.finish decides the
// response from the complete text (server/tool_stream.py Stopped).
public sealed class StoppedException : Exception;

// Stream tool calls while the model writes them (server/tool_stream.py).
//
// The id and name go out when the function tag closes and the name passes the request's tool policy. A string-only
// parameter streams as JSON-escaped text; any other parameter goes out when it closes and validates. The closing
// brace waits for the whole call to validate. For a valid call, the joined argument deltas are byte-equal to the
// arguments ToolOutput.finish returns. A value of a strict tool ends where the parser ends it (tool_frame.value_close):
// a JSON string can hold the parameter end tag, and any strict value can hold the call end tag.
public sealed class ToolCallStream
{
    // A string with any of these rules is checked whole before it goes out.
    private static readonly IReadOnlyList<string> StringRules = new[]
    { "enum", "const", "minLength", "maxLength", "anyOf", "allOf", "oneOf", "not", "$ref" };

    // The tags a streamed value can end at.
    private static readonly IReadOnlyList<string> ValueTags = new[] { ToolFrame.ParameterClose, ToolFrame.End };

    private enum State
    {
        Between,
        Function,
        Parameters,
        String,
        Value,
        CallEnd,
    }

    private readonly Request _request;
    private readonly IReadOnlyDictionary<string, object?> _definitions;
    private readonly bool _whole;
    private readonly WorkBudget _budget = new();
    private readonly List<Dictionary<string, object?>> _calls = new();   // id, name, sent
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private int _pos;
    private State _state = State.Between;
    private bool _stopped;
    private int _callStart;
    private bool _strict;
    private object? _schema = new Dictionary<string, object?>();
    private Dictionary<string, object?> _properties = new(StringComparer.Ordinal);
    private string _key = "";
    private int _valueStart;
    private int _valueSent;
    private bool? _raw;
    private int _scan;

    public ToolCallStream(Request request, IReadOnlyDictionary<string, object?> definitions, bool whole = false)
    {
        _request = request;
        _definitions = definitions;
        _whole = whole;
    }

    // The calls this stream has started: id, name and the argument text already sent.
    public IReadOnlyList<Dictionary<string, object?>> Calls => _calls;

    // Deltas for the new part of text (everything from the first call start tag).
    public List<Dictionary<string, object?>> Advance(string text)
    {
        var deltas = new List<Dictionary<string, object?>>();
        if (_stopped) return deltas;
        try
        {
            while (Step(text, deltas)) { }
        }
        catch (Exception error) when (error is StoppedException or ApiError or ValueError or InvalidCastException)
        {
            _stopped = true;
        }
        return deltas;
    }

    // Each state returns true when it moved on and the loop should run the next state.
    private bool Step(string text, List<Dictionary<string, object?>> deltas) => _state switch
    {
        State.Between => Between(text, deltas),
        State.Function => Function(text, deltas),
        State.Parameters => Parameters(text, deltas),
        State.String => String(text, deltas),
        State.Value => Value(text, deltas),
        _ => CallEnd(text, deltas),
    };

    private bool Between(string text, List<Dictionary<string, object?>> deltas)
    {
        var rest = text[_pos..];
        var stripped = rest.TrimStart();
        if (stripped.Length == 0) return false;
        if (stripped.StartsWith(ToolFrame.Start, StringComparison.Ordinal))
        {
            _pos += rest.Length - stripped.Length + ToolFrame.Start.Length;
            _callStart = _pos;
            _state = State.Function;
            return true;
        }
        if (ToolFrame.Start.StartsWith(stripped, StringComparison.Ordinal)) return false;
        throw new StoppedException();
    }

    private bool Function(string text, List<Dictionary<string, object?>> deltas)
    {
        var rest = text[_pos..];
        var stripped = rest.TrimStart();
        if (stripped.Length == 0) return false;
        if (!stripped.StartsWith(ToolCalls.FunctionOpen, StringComparison.Ordinal))
        {
            if (ToolCalls.FunctionOpen.StartsWith(stripped, StringComparison.Ordinal)) return false;
            throw new StoppedException();
        }
        var close = stripped.IndexOf('>');
        if (close < 0)
        {
            if (HoldsBreak(stripped[ToolCalls.FunctionOpen.Length..])) throw new StoppedException();
            return false;
        }
        var name = stripped[(ToolCalls.FunctionOpen.Length)..close];
        if (name.Length == 0 || HoldsBreak(name)) throw new StoppedException();
        CheckPolicy(name);
        var definition = (Dictionary<string, object?>)_definitions[name]!;
        _strict = definition.GetValueOrDefault("strict") is true;
        _schema = definition.TryGetValue("parameters", out var pv) ? pv : new Dictionary<string, object?>();
        var resolved = ToolSchema.Resolve(_schema, _schema, _budget);
        _properties = resolved is Dictionary<string, object?> rd && rd.TryGetValue("properties", out var pr)
            ? pr as Dictionary<string, object?> ?? new Dictionary<string, object?>()
            : new Dictionary<string, object?>();
        _keys.Clear();
        var id = "call_" + Guid.NewGuid().ToString("N");
        _calls.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = id, ["name"] = name, ["sent"] = "" });
        deltas.Add(Delta(_calls.Count - 1, ("id", id), ("type", "function"),
            ("function", new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = name, ["arguments"] = "" })));
        _pos += rest.Length - stripped.Length + close + 1;
        _state = State.Parameters;
        return true;
    }

    // The checks that can fail before the first delta: the name and the request's tool policy.
    private void CheckPolicy(string name)
    {
        var choice = _request.ToolChoice;
        var named = choice is Dictionary<string, object?> cd && cd["function"] is Dictionary<string, object?> cf
            ? cf["name"] as string
            : null;
        if (!_definitions.ContainsKey(name) || choice is "none" || _calls.Count >= 128 ||
            (named is not null && named != name) || (!_request.ParallelToolCalls && _calls.Count > 0))
            throw new StoppedException();
    }

    private bool Parameters(string text, List<Dictionary<string, object?>> deltas)
    {
        var rest = text[_pos..];
        var stripped = rest.TrimStart();
        if (stripped.Length == 0) return false;
        var skip = rest.Length - stripped.Length;
        if (stripped.StartsWith(ToolFrame.FunctionClose, StringComparison.Ordinal))
        {
            _pos += skip + ToolFrame.FunctionClose.Length;
            _state = State.CallEnd;
            return true;
        }
        if (!stripped.StartsWith(ToolFrame.ParameterOpen, StringComparison.Ordinal))
        {
            if (ToolFrame.ParameterOpen.StartsWith(stripped, StringComparison.Ordinal) ||
                ToolFrame.FunctionClose.StartsWith(stripped, StringComparison.Ordinal)) return false;
            throw new StoppedException();
        }
        var close = stripped.IndexOf('>');
        if (close < 0)
        {
            if (HoldsBreak(stripped[ToolFrame.ParameterOpen.Length..])) throw new StoppedException();
            return false;
        }
        var key = stripped[(ToolFrame.ParameterOpen.Length)..close];
        if (key.Length == 0 || HoldsBreak(key) || !_keys.Add(key)) throw new StoppedException();
        _key = key;
        _pos += skip + close + 1;
        _valueStart = _pos;
        _valueSent = 0;
        // A strict value in the grammar's form: raw is its reader's mode; scan is where the next end tag search starts.
        _raw = _strict && _properties.ContainsKey(key) ? ToolFrame.RawString(_properties[key], _schema, _budget) : null;
        _scan = 0;
        _state = StreamsAsString(key) ? State.String : State.Value;
        if (_state == State.String)
            Send(deltas, (_keys.Count == 1 ? "{" : ",") + JsonRender.ToText(key) + ":\"");
        return true;
    }

    private bool StreamsAsString(string key)
    {
        if (!_properties.TryGetValue(key, out var schema) || schema is not Dictionary<string, object?> declared)
            return false;
        if (StringRules.Any(declared.ContainsKey)) return false;
        return ToolSchema.Types(declared, _schema, _budget).SetEquals(new[] { "string" });
    }

    // Where the value ends, or null while open. A strict value in the grammar's form ends as the final parser reads
    // it (tool_frame.value_close). Any other value ends at its first parameter end tag, and the final parser cuts its
    // call at the first call end tag.
    private int? ValueEnd(string raw)
    {
        if (_raw is not null)
        {
            // The value can close only at a parameter end tag: read it again only when a new one arrives, so a long
            // value costs one read per tag, not one per piece. Off-form text found later only waits; finish decides.
            var tag = raw.IndexOf(ToolFrame.ParameterClose, _scan, StringComparison.Ordinal);
            if (tag >= 0)
            {
                _scan = tag + ToolFrame.ParameterClose.Length;
                var structured = ToolFrame.ValueClose(raw, 0, _raw.Value);
                if (structured is not null) return structured == ToolFrame.Open ? null : structured;
            }
        }
        var close = raw.IndexOf(ToolFrame.ParameterClose, StringComparison.Ordinal);
        var end = raw.IndexOf(ToolFrame.End, StringComparison.Ordinal);
        if (end >= 0 && (close < 0 || end < close)) throw new StoppedException();
        return close >= 0 ? close : null;
    }

    private bool String(string text, List<Dictionary<string, object?>> deltas)
    {
        var raw = text[_valueStart..];
        var close = ValueEnd(raw);
        string value;
        if (close is null)
        {
            // Hold text that can still become a closing tag, and a newline that the closing tag would strip.
            var ready = raw[..(raw.Length - HeldTags(raw))];
            if (ready.EndsWith("\n", StringComparison.Ordinal)) ready = ready[..^1];
            if (ready.Length == 0) return false;
            value = ready.StartsWith("\n", StringComparison.Ordinal) ? ready[1..] : ready;
        }
        else
        {
            value = raw[..close.Value];
            if (value.StartsWith("\n", StringComparison.Ordinal)) value = value[1..];
            if (value.EndsWith("\n", StringComparison.Ordinal)) value = value[..^1];
        }
        if (value.Length > _valueSent)
        {
            Send(deltas, JsonRender.ToText(value[_valueSent..])[1..^1]);   // the escaped text between the quotes
            _valueSent = value.Length;
        }
        if (close is null) return false;
        Send(deltas, "\"");
        _pos = _valueStart + close.Value + ToolFrame.ParameterClose.Length;
        _state = State.Parameters;
        return true;
    }

    private bool Value(string text, List<Dictionary<string, object?>> deltas)
    {
        var raw = text[_valueStart..];
        var close = ValueEnd(raw);
        if (close is null) return false;
        // As the final parser: a schema-only failure keeps the value (tool_output.UncheckedCodes), so the stream goes on.
        var parsed = ToolCalls.ArgumentValue(raw[..close.Value],
            _properties.TryGetValue(_key, out var ps) ? ps : new Dictionary<string, object?>(), _schema, _budget,
            _strict ? null : new List<string>(), _whole);
        Send(deltas, (_keys.Count == 1 ? "{" : ",") + JsonRender.ToText(_key) + ":" + JsonRender.ToText(parsed));
        _pos = _valueStart + close.Value + ToolFrame.ParameterClose.Length;
        _state = State.Parameters;
        return true;
    }

    private bool CallEnd(string text, List<Dictionary<string, object?>> deltas)
    {
        var rest = text[_pos..];
        var end = rest.IndexOf(ToolFrame.End, StringComparison.Ordinal);
        if (end < 0)
        {
            var trimmed = rest.Trim();
            if (trimmed.Length > 0 && !ToolFrame.End.StartsWith(trimmed, StringComparison.Ordinal))
                throw new StoppedException();
            return false;
        }
        if (rest[..end].Trim().Length > 0) throw new StoppedException();
        var call = ToolCalls.ParseFunction(text[_callStart..(_pos + end)], _definitions, _budget, new List<string>(),
            whole: _whole);
        var arguments = (string)((Dictionary<string, object?>)call["function"]!)["arguments"]!;
        var sent = (string)_calls[^1]["sent"]!;
        if (!arguments.StartsWith(sent, StringComparison.Ordinal)) throw new StoppedException();
        Send(deltas, arguments[sent.Length..]);
        _pos += end + ToolFrame.End.Length;
        _state = State.Between;
        return true;
    }

    private void Send(List<Dictionary<string, object?>> deltas, string piece)
    {
        if (piece.Length == 0) return;
        var call = _calls[^1];
        call["sent"] = (string)call["sent"]! + piece;
        deltas.Add(Delta(_calls.Count - 1, ("function", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["arguments"] = piece,
        })));
    }

    private static Dictionary<string, object?> Delta(int index, params (string K, object? V)[] parts)
    {
        var entry = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = (long)index };
        foreach (var (key, value) in parts) entry[key] = value;
        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["tool_calls"] = new List<object?> { entry } };
    }

    // Length of the longest suffix of text that can still grow into one of the value tags.
    private static int HeldTags(string text)
    {
        var cap = ValueTags.Max(tag => tag.Length) - 1;
        for (var length = Math.Min(text.Length, cap); length > 0; length--)
            foreach (var tag in ValueTags)
                if (tag.StartsWith(text.AsSpan(text.Length - length), StringComparison.Ordinal)) return length;
        return 0;
    }

    private static bool HoldsBreak(string text) => text.IndexOfAny(['<', '\r', '\n']) >= 0;
}