using System.Text.RegularExpressions;

namespace Server.Model;

// Read a strict call by its structure (server/tool_frame.py).
//
// The grammar of a strict tool lets an argument hold an end tag: a raw string excludes only the parameter close
// tag, and a JSON value can hold any tag inside a JSON string. So the end of a strict call is not its first end
// tag. A call in the grammar's form is read tag by tag: a raw string ends at its first parameter close, a JSON
// array/object/string at its closing bracket or quote. Any other text keeps the first end tag.
//
// Scan results are three-valued, mirroring Python: a non-negative index, Open (-1, "the text ends inside the
// structure"), or null ("not in the grammar's form"). Functions that never yield null return a plain int.
public static class ToolFrame
{
    // Tag text is assembled from parts so no literal call/parameter/tool tag appears verbatim in this source.
    public const string Start = "<tool_" + "call>";
    public const string End = "</tool_" + "call>";
    public const string FunctionClose = "</" + "function>";
    public const string ParameterOpen = "<" + "parameter=";
    public const string ParameterClose = "</" + "parameter>";
    public const int Open = -1;

    // The tags of the checkpoint's call form; tool_output builds its CHECKPOINT form from them.
    public static readonly Regex Function = new(@"<function=([^<>\r\n]+)>\s*", RegexOptions.CultureInvariant);
    public static readonly Regex Parameter = new(@"<parameter=([^<>\r\n]+)>", RegexOptions.CultureInvariant);
    private const string Whitespace = " \t\n\r";
    private static readonly HashSet<char> Scalar = new("0123456789+-.eEtruefalsn");

    public static int Skip(string text, int pos)
    {
        while (pos < text.Length && Whitespace.Contains(text[pos])) pos++;
        return pos;
    }

    // The index after the JSON array, object or string at text[pos:], or Open. Brackets are counted, not matched:
    // the parser's JSON check reads the value itself.
    public static int JsonEnd(string text, int pos)
    {
        var depth = 0;
        var str = false;
        var index = pos;
        while (index < text.Length)
        {
            var ch = text[index];
            if (str)
            {
                if (ch == '\\') index++;
                else if (ch == '"') { str = false; if (depth == 0) return index + 1; }
            }
            else if (ch == '"') str = true;
            else if (ch is '[' or '{') depth++;
            else if (ch is ']' or '}') { depth--; if (depth == 0) return index + 1; }
            index++;
        }
        return Open;
    }

    // True for a parameter the parser keeps as raw text (its schema declares exactly the string type).
    public static bool RawString(object? schema, object? root, WorkBudget budget) =>
        ToolSchema.Types(schema, root, budget).SetEquals(new[] { "string" });

    // The index of the parameter close tag that closes the value at text[pos:], Open, or null when the text is not
    // in the grammar's form.
    public static int? ValueClose(string text, int pos, bool raw)
    {
        if (raw) return text.IndexOf(ParameterClose, pos, StringComparison.Ordinal);
        var start = Skip(text, pos);
        if (start == text.Length) return Open;
        int end;
        if (text[start] is '"' or '[' or '{')
        {
            end = JsonEnd(text, start);
            if (end == Open) return Open;
        }
        else // a number, true, false or null: it holds no tag
        {
            end = start;
            while (end < text.Length && Scalar.Contains(text[end])) end++;
        }
        var close = Skip(text, end);
        if (text.AsSpan(close).StartsWith(ParameterClose, StringComparison.Ordinal)) return close;
        return ParameterClose.StartsWith(text[close..], StringComparison.Ordinal) ? Open : null;
    }

    // The (properties, root) of a strict tool, or null for a tool that is not strict or not advertised.
    public static (Dictionary<string, object?> Properties, object? Root)? StrictParameters(
        string name, IReadOnlyDictionary<string, object?> definitions, WorkBudget budget)
    {
        if (!definitions.TryGetValue(name, out var def) || def is not Dictionary<string, object?> d) return null;
        if (!d.TryGetValue("strict", out var strict) || strict is not true) return null;
        var root = d.TryGetValue("parameters", out var p) ? p : new Dictionary<string, object?>();
        var resolved = ToolSchema.Resolve(root, root, budget);
        var properties = resolved is Dictionary<string, object?> rd && rd.TryGetValue("properties", out var pv)
            ? pv as Dictionary<string, object?> ?? new Dictionary<string, object?>()
            : new Dictionary<string, object?>();
        return (properties, root);
    }

    // The index of the end tag that closes a strict call whose function tag is at text[pos:], Open, or null when
    // the call is not a strict call in the grammar's form.
    public static int? StrictEnd(string text, int pos, IReadOnlyDictionary<string, object?> definitions, WorkBudget budget)
    {
        var function = Function.At(text, Skip(text, pos));
        var strict = function.Success ? StrictParameters(function.Groups[1].Value, definitions, budget) : null;
        if (strict is null) return null;
        var (properties, root) = strict.Value;
        var index = function.Index + function.Length;
        while (true)
        {
            index = Skip(text, index);
            var rest = text[index..];
            if (rest.StartsWith(FunctionClose, StringComparison.Ordinal))
            {
                index = Skip(text, index + FunctionClose.Length);
                if (text.AsSpan(index).StartsWith(End, StringComparison.Ordinal)) return index;
                return End.StartsWith(text[index..], StringComparison.Ordinal) ? Open : null;
            }
            var parameter = Parameter.At(text, index);
            if (!parameter.Success)
            {
                var name = rest.StartsWith(ParameterOpen, StringComparison.Ordinal) ? rest[ParameterOpen.Length..] : null;
                var partial = ParameterOpen.StartsWith(rest, StringComparison.Ordinal)
                              || FunctionClose.StartsWith(rest, StringComparison.Ordinal)
                              || (name is not null && name.IndexOfAny(['<', '>', '\r', '\n']) < 0);
                return partial ? Open : null;
            }
            var pname = parameter.Groups[1].Value;
            if (!properties.ContainsKey(pname)) return null;
            var close = ValueClose(text, parameter.Index + parameter.Length, RawString(properties[pname], root, budget));
            if (close is null or Open) return close;
            index = close.Value + ParameterClose.Length;
        }
    }

    // The index of the end tag that closes the call at text[start:] (it starts with the start tag), or Open.
    public static int CallEnd(string text, int start, IReadOnlyDictionary<string, object?> definitions, WorkBudget budget)
    {
        var end = StrictEnd(text, start + Start.Length, definitions, budget);
        return end is null ? text.IndexOf(End, start + Start.Length, StringComparison.Ordinal) : end.Value;
    }
}