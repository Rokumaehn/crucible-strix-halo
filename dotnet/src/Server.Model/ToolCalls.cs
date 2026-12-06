using System.Text.Json;
using System.Text.RegularExpressions;

namespace Server.Model;

// Parse the checkpoint's typed XML-like calls into strict OpenAI tool calls (server/tool_output.py). The stateful
// parser (ToolOutput) and the streaming reader (ToolCallStream) live beside this; the free functions here are shared
// by both. Values use the object? convention from JsonValue.cs.
public static class ToolCalls
{
    public static readonly IReadOnlyList<string> CallStarts = new[] { ToolFrame.Start, ToolInvoke.Start };

    // The checkpoint's call form: the block is the text between the call start tag and its end tag.
    public static readonly CallForm Checkpoint = new(ToolFrame.Function, ToolFrame.Parameter, ToolFrame.FunctionClose);

    // Prose that starts with the invoke tag is checked again while it is at most this long, then each time it doubles.
    public const int Recheck = 256;

    public const string FunctionOpen = "<" + "function=";

    // Reason codes of calls that went out with a schema-only failure (design decision, Oct 8): a complete,
    // well-formed call that fails only these checks goes out as a tool call, so the client can tell the model the
    // exact error. Structural and policy failures keep the content fallback.
    public static readonly IReadOnlyList<string> UncheckedCodes =
        new[] { "schema_mismatch", "parameter_json", "unknown_function" };

    // JavaScript writes an integral number below 1e21 with no fraction. The rule stops at 2**53: above it a
    // JavaScript integer loses digits, and a client could put a large integer in a fixed-width integer type.
    public const double WholeLimit = 9007199254740992.0;

    private static readonly Regex PassName = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);

    // The index of the first call start tag in text[start:], or -1.
    public static int FirstStart(string text, int start = 0)
    {
        var best = -1;
        foreach (var tag in CallStarts)
        {
            var index = text.IndexOf(tag, start, StringComparison.Ordinal);
            if (index >= 0 && (best < 0 || index < best)) best = index;
        }
        return best;
    }

    // Length of the longest suffix of text that can still grow into a call start tag.
    public static int Held(string text)
    {
        for (var length = Math.Min(text.Length, ToolFrame.Start.Length - 1); length > 0; length--)
            foreach (var tag in CallStarts)
                if (tag.StartsWith(text.AsSpan(text.Length - length), StringComparison.Ordinal)) return length;
        return 0;
    }

    // code is a fixed reason (usage tool_call_invalid); the message stays server text, never model text.
    public static ApiError Malformed(string message, string code) =>
        new("Malformed model tool call: " + message, null, 502, code);

    // Record a schema-only failure when the call may pass through (soft is a list), else raise it.
    public static void Unchecked(List<string>? soft, string code, string message)
    {
        if (soft is null) throw Malformed(message, code);
        soft.Add(code);
    }

    // The value with each integral float of at most 2**53 in magnitude as an integer of the same value
    // (1.0 -> 1, -0.0 -> 0), so a JavaScript client's JSON.parse/JSON.stringify round trip gives the same values.
    public static object? WholeNumbers(object? value)
    {
        switch (value)
        {
            case double d when d == Math.Floor(d) && Math.Abs(d) <= WholeLimit:
                return (long)d;
            case Dictionary<string, object?> dict:
                var rebuilt = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, item) in dict) rebuilt[key] = WholeNumbers(item);
                return rebuilt;
            case List<object?> list:
                return list.Select(WholeNumbers).ToList();
            default:
                return value;
        }
    }

    // The parsed parameter. With soft (a list), a value that fails its schema keeps its parsed form, and a value that
    // is not JSON for a non-string type stays the raw string; the codes go to soft.
    public static object? ArgumentValue(string raw, object? schema, object? root, WorkBudget budget,
        List<string>? soft = null, bool whole = false)
    {
        var value = raw.StartsWith("\n", StringComparison.Ordinal) ? raw[1..] : raw;
        if (value.EndsWith("\n", StringComparison.Ordinal)) value = value[..^1];
        var declared = ToolSchema.Types(schema, root, budget);
        object? parsed;
        if (declared.SetEquals(new[] { "string" })) parsed = value;
        else
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                parsed = JsonFromElement.FromParsed(document.RootElement);
            }
            catch (Exception error) when (error is JsonException or ValueError) // malformed text, or a duplicate field
            {
                if (declared.Count > 0 && !declared.Contains("string"))
                {
                    Unchecked(soft, "parameter_json", "a parameter is not valid JSON for its declared type.");
                    return JsonValue.Validate(value, "tool_calls", 1);
                }
                parsed = value;
            }
        }
        try
        {
            // Depth 1: the value sits inside the arguments object, as the next request's history check counts it.
            parsed = JsonValue.Validate(parsed, "tool_calls", 1);
            if (whole) parsed = WholeNumbers(parsed);
        }
        catch (ApiError)
        {
            if (soft is null) throw;
            soft.Add("parameter_json"); // for example 1e999: JSON, but not a finite value; the raw text goes out
            return value;
        }
        if (!ToolSchema.Matches(parsed, schema, root, budget))
            Unchecked(soft, "schema_mismatch", "a parameter does not match its advertised schema.");
        return parsed;
    }

    // One call. soft=null checks the schema strictly; a list lets schema-only failures pass (see UncheckedCodes). A
    // tool with strict: true always checks strictly: its client expects only valid arguments. form gives the tags:
    // the checkpoint's (the block is the text between the call tags) or ToolInvoke.InvokeForm (the block is the whole
    // invoke block).
    public static Dictionary<string, object?> ParseFunction(string block, IReadOnlyDictionary<string, object?> definitions,
        WorkBudget budget, List<string>? soft = null, CallForm? form = null, bool whole = false)
    {
        form ??= Checkpoint;
        var body = block.TrimStart();
        var match = form.Function.At(body, 0);
        if (!match.Success) throw Malformed("expected a function tag.", "function_tag");
        var name = match.Groups[1].Value;
        definitions.TryGetValue(name, out var definition);
        var strict = definition is Dictionary<string, object?> dd && dd.GetValueOrDefault("strict") is true;
        if (definition is null)
        {
            if (!PassName.IsMatch(name)) soft = null;
            Unchecked(soft, "unknown_function", "the function is not advertised.");
        }
        else if (strict) soft = null;

        var schema = definition is Dictionary<string, object?> df && df.TryGetValue("parameters", out var pv)
            ? pv
            : new Dictionary<string, object?>();
        var resolved = ToolSchema.Resolve(schema, schema, budget);
        var properties = resolved is Dictionary<string, object?> rd && rd.TryGetValue("properties", out var pr)
            ? pr as Dictionary<string, object?> ?? new Dictionary<string, object?>()
            : new Dictionary<string, object?>();

        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        var position = match.Index + match.Length;
        var first = soft?.Count ?? 0;
        while (!body[position..].TrimStart().StartsWith(form.Close, StringComparison.Ordinal))
        {
            var tail = body[position..];
            position += tail.Length - tail.TrimStart().Length;
            var parameter = form.Parameter.At(body, position);
            if (!parameter.Success) throw Malformed("expected a parameter tag or function end.", "parameter_tag");
            var key = parameter.Groups[1].Value;
            if (arguments.ContainsKey(key)) throw Malformed("parameter names must be unique.", "duplicate_parameter");
            int? close = null;
            if (strict && properties.ContainsKey(key))
                // A strict value can hold the tag inside a JSON string (tool_frame.py).
                close = ToolFrame.ValueClose(body, parameter.Index + parameter.Length,
                    ToolFrame.RawString(properties[key], schema, budget));
            close ??= body.IndexOf(ToolFrame.ParameterClose, parameter.Index + parameter.Length, StringComparison.Ordinal);
            if (close == ToolFrame.Open) throw Malformed("a parameter end tag is missing.", "incomplete_call");
            arguments[key] = ArgumentValue(body[(parameter.Index + parameter.Length)..close.Value],
                properties.TryGetValue(key, out var ps) ? ps : new Dictionary<string, object?>(), schema, budget, soft, whole);
            position = close.Value + ToolFrame.ParameterClose.Length;
        }
        var rest = body[position..].TrimStart()[form.Close.Length..];
        if (!string.IsNullOrWhiteSpace(rest)) throw Malformed("unexpected text after the function end.", "unexpected_text");
        // A parameter that already failed also fails the object; one code per cause.
        if (!ToolSchema.Matches(arguments, schema, schema, budget) && (soft is null || soft.Count == first))
            Unchecked(soft, "schema_mismatch", "arguments do not match the advertised object schema.");
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = "call_" + Guid.NewGuid().ToString("N"),
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = name,
                ["arguments"] = JsonRender.ToText(arguments),
            },
        };
    }
}