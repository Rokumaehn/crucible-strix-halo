using System.Text;
using System.Text.Json;

namespace Server.Model;

// Strict bounded JSON values for templates and generated tool arguments (server/json_values.py).
//
// Parsed JSON is represented with an object? convention that mirrors the Python dynamic values the
// server ports line for line: null -> null, bool -> bool, integer -> long, float -> double,
// string -> string, array -> List<object?>, object -> Dictionary<string, object?> (insertion ordered).
// JsonFromElement converts a request body element into that form; JsonRender writes it back as compact
// JSON (ensure_ascii false, like Python's json.dumps(separators=(",", ":"))).
public static class JsonFromElement
{
    // A JsonElement to the object? convention. Numbers become long when integral and in range, else double.
    public static object? From(JsonElement element) => From(element, true);

    // The tool-argument parser reads model text the way json.loads does: a number too large for a double stays
    // non-finite here and JsonValue.Validate refuses it later (tool_output.argument_value), as Python does.
    internal static object? FromParsed(JsonElement element) => From(element, false);

    private static object? From(JsonElement element, bool strict) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => FromNumber(element, strict),
        JsonValueKind.Array => element.EnumerateArray().Select(item => From(item, strict)).ToList(),
        JsonValueKind.Object => FromObject(element),
        _ => throw new ApiError("Use finite JSON values only."),
    };

    private static object? FromNumber(JsonElement element, bool strict)
    {
        if (element.TryGetInt64(out var integral)) return integral;
        var value = element.GetDouble();
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            if (!strict) return value;
            throw new ApiError("Use finite JSON values only.");
        }
        return value;
    }

    private static Dictionary<string, object?> FromObject(JsonElement element)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (result.ContainsKey(property.Name)) throw new ValueError("duplicate JSON field");
            result[property.Name] = From(property.Value);
        }
        return result;
    }
}

// Raised for a malformed value during parsing/validation; callers turn it into the fixed ApiError text.
public sealed class ValueError(string message) : Exception(message);

public static class JsonValue
{
    public const int MaxDepth = 64;

    // json_arguments: the JSON object behind tool arguments. Text is parsed the way json.loads reads it (no
    // duplicate fields, no NaN/Infinity); a value that is already text-free is validated as it stands. The
    // parse failure keeps json_arguments' fixed wording, while json_value's own ApiError propagates unchanged.
    public static Dictionary<string, object?> Arguments(object? value, string field)
    {
        object? parsed;
        if (value is string text)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                parsed = JsonFromElement.From(doc.RootElement.Clone());
            }
            catch (Exception error) when (error is JsonException or ValueError)
            {
                throw new ApiError("Tool arguments must contain valid JSON without duplicate fields.", field);
            }
        }
        else parsed = value;

        parsed = Validate(parsed, field);
        if (parsed is not Dictionary<string, object?> dict)
            throw new ApiError("Tool arguments must be a JSON object.", field);
        return dict;
    }

    // history_arguments: the arguments of an assistant tool call in the history. A streamed call the server
    // later judged invalid reaches the client as a prefix of its JSON object ("", or a cut after a value or
    // inside a string value), and a client that joins the deltas sends that prefix back. Refusing it stopped
    // the session, so exactly these prefixes are closed here; anything else still needs valid JSON.
    public static Dictionary<string, object?> HistoryArguments(object? value, string field)
    {
        if (value is string s && s.Length > 0 && !s.StartsWith('{'))
            return Arguments(s, field);
        if (Equals(value, "")) return new Dictionary<string, object?>();
        try
        {
            return Arguments(value, field);
        }
        catch (ApiError)
        {
            if (value is not string text) throw;
            foreach (var suffix in new[] { "}", "\"}" })
            {
                try { return Arguments(text + suffix, field); }
                catch (ApiError) { /* a cut inside a string value closes with "} , one after a value with } */ }
            }
            throw;
        }
    }

    // json_object: reject duplicate fields while parsing an object's pairs (the convention dictionary
    // already rejects them, so this guards any pair-sequence source).
    public static Dictionary<string, object?> JsonObject(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            if (result.ContainsKey(key)) throw new ValueError("duplicate JSON field");
            result[key] = value;
        }
        return result;
    }

    // json_value: a finite JSON value within 64 levels, normalised to the convention. Throws ApiError.
    public static object? Validate(object? value, string field, int depth = 0)
    {
        if (depth > MaxDepth) throw new ApiError("JSON nesting must not exceed 64 levels.", field);
        if (value is null || value is bool || value is long) return value;
        if (value is string s)
        {
            CheckUnicode(s, field);
            return value;
        }
        if (value is double d)
        {
            if (double.IsFinite(d)) return d;
            throw new ApiError("Use finite JSON values only.", field);
        }
        if (value is List<object?> list) return list.Select(item => Validate(item, field, depth + 1)).ToList();
        if (value is Dictionary<string, object?> dict)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, item) in dict)
            {
                CheckUnicode(key, field);
                result[key] = Validate(item, field, depth + 1);
            }
            return result;
        }
        throw new ApiError("Use finite JSON values only.", field);
    }

    private static void CheckUnicode(string text, string field)
    {
        // Python encodes to utf-8 and refuses surrogates; .NET strings can hold unpaired surrogates, so
        // scan for any high surrogate not followed by a low one (and any lone low surrogate).
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!char.IsSurrogate(c)) continue;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    throw new ApiError("Text must contain valid Unicode.", field);
                i++;
            }
            else
                throw new ApiError("Text must contain valid Unicode.", field);
        }
    }

    // The JSON category of a convention value (tool_schema.category): null/boolean/integer/number/string/object/array.
    public static string Category(object? value) => value switch
    {
        null => "null",
        bool => "boolean",
        long => "integer",
        double d => d == Math.Floor(d) && !double.IsInfinity(d) ? "integer" : "number",
        string => "string",
        Dictionary<string, object?> => "object",
        List<object?> => "array",
        _ => "invalid",
    };
}

public static class JsonRender
{
    // Compact JSON text of a convention value, matching Python json.dumps(ensure_ascii=False,
    // allow_nan=False, separators=(",", ":")). Non-ASCII stays literal; NaN/Infinity are refused.
    public static string ToText(object? value)
    {
        var builder = new StringBuilder();
        Write(builder, value);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null: builder.Append("null"); break;
            case bool b: builder.Append(b ? "true" : "false"); break;
            case long l: builder.Append(l.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            case double d:
                if (double.IsNaN(d) || double.IsInfinity(d)) throw new ValueError("nonfinite JSON");
                builder.Append(d.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case string s: WriteString(builder, s); break;
            case List<object?> list:
                builder.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0) builder.Append(',');
                    Write(builder, list[i]);
                }
                builder.Append(']');
                break;
            case Dictionary<string, object?> dict:
                builder.Append('{');
                var first = true;
                foreach (var (key, item) in dict)
                {
                    if (!first) builder.Append(',');
                    first = false;
                    WriteString(builder, key);
                    builder.Append(':');
                    Write(builder, item);
                }
                builder.Append('}');
                break;
            default: throw new ValueError("unsupported JSON value");
        }
    }

    // A JSON string with the escapes Python's json emits (ensure_ascii false keeps non-ASCII literal).
    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var ch in value)
            switch (ch)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (ch < ' ') builder.Append("\\u").Append(((int)ch).ToString("x4"));
                    else builder.Append(ch);
                    break;
            }
        builder.Append('"');
    }
}