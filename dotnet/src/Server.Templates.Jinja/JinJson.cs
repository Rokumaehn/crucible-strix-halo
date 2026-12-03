using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Server.Templates.Jinja;

// JSON in the two directions the template needs:
//   ToJson   - the |tojson filter, byte-identical to Python json.dumps(value, ensure_ascii=False)
//              (default separators ", " and ": ", insertion order, no HTML escaping, unicode kept).
//   FromJson - loads a JsonElement into the Jinja value model, preserving object key order.
public static class JinJson
{
    public static string ToJson(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case double d:
                sb.Append(FormatFloat(d));
                break;
            case string s:
                WriteString(sb, s);
                break;
            case JinList list:
                WriteSeq(sb, list.Items);
                break;
            case JinTuple tuple:
                WriteSeq(sb, tuple.Items);
                break;
            case JinDict dict:
                sb.Append('{');
                var first = true;
                foreach (var (k, v) in dict.Pairs())
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    WriteString(sb, k);
                    sb.Append(": ");
                    Write(sb, v);
                }
                sb.Append('}');
                break;
            default:
                throw new InvalidOperationException($"Object of type {value.GetType().Name} is not JSON serializable");
        }
    }

    private static void WriteSeq(StringBuilder sb, IReadOnlyList<object?> items)
    {
        sb.Append('[');
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            Write(sb, items[i]);
        }
        sb.Append(']');
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c); // ensure_ascii=False: keep non-ASCII literally
                    break;
            }
        }
        sb.Append('"');
    }

    private static string FormatFloat(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
            throw new InvalidOperationException("Out of range float values are not JSON compliant");
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        if (text.Contains('E')) text = text.Replace("E", "e");
        if (!text.Contains('.') && !text.Contains('e')) text += ".0";
        return text;
    }

    public static object? FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => ReadObject(element),
        JsonValueKind.Array => ReadArray(element),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.Number => element.TryGetInt64(out var l) ? (object)l : element.GetDouble(),
        _ => null,
    };

    private static JinDict ReadObject(JsonElement element)
    {
        var dict = new JinDict();
        foreach (var property in element.EnumerateObject())
            dict.Set(property.Name, FromJson(property.Value));
        return dict;
    }

    private static JinList ReadArray(JsonElement element)
    {
        var list = new JinList();
        foreach (var item in element.EnumerateArray())
            list.Items.Add(FromJson(item));
        return list;
    }
}
