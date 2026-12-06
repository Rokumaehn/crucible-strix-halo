using System.Text.RegularExpressions;

namespace Server.Model;

// The tags of one call form: the function start tag (its name is group 1), the parameter tag, the function end tag.
// tool_output.parse_function reads a block in either form: the checkpoint's (tool_output.Checkpoint) or this one.
public sealed record CallForm(Regex Function, Regex Parameter, string Close);

// Read the invoke-form tool call structurally (server/tool_invoke.py). Some agent clients and models write a call
// as an invoke start tag, parameter tags with only whitespace between them, and an invoke end tag. tool_output
// parses such a block with the same checks as a tool_call block.
//
// Scan results are four-valued, mirroring Python: a non-negative index, Open (-1, the text can still grow into a
// block), Broken (-2, a block that had a parameter tag then left the form), or null (prose).
public static class ToolInvoke
{
    // Tag text is assembled from parts so no literal invoke/parameter/tool tag appears verbatim in this source.
    public const string Start = "<" + "invoke";
    public const string End = "</" + "invoke>";
    public const int Broken = -2;

    private const string NameFragment = "\"([^\"<>\\r\\n]+)\"";       // a quoted name: "([^"<>\r\n]+)"
    private const string OpenQuote = "name=\"[^\"<>\\r\\n]*";         // an opened-but-unquoted name attribute
    private static readonly Regex OpenTag = BuildTag("<" + "invoke");
    private static readonly Regex ParameterTag = BuildTag("<" + "parameter");
    private static readonly Regex Space = new(@"\s*", RegexOptions.CultureInvariant);
    private static readonly Regex GrowingInvoke = BuildGrowing("invoke");
    private static readonly Regex GrowingParameter = BuildGrowing("parameter");

    public static readonly CallForm InvokeForm = new(OpenTag, ParameterTag, End);

    private static Regex BuildTag(string tag) =>
        new(Regex.Escape(tag) + "\\s+name=" + NameFragment + "\\s*>", RegexOptions.CultureInvariant);

    private static Regex BuildGrowing(string word) =>
        new("\\A" + Regex.Escape("<" + word) + "\\s+(?:n|na|nam|name|name=|" + OpenQuote + "|name=" + NameFragment + "\\s*)?\\z",
            RegexOptions.CultureInvariant);

    // True when rest (it holds no complete tag) can still grow into the named tag with a name attribute.
    private static bool Growing(string rest, string word)
    {
        var tag = "<" + word;
        if (tag.StartsWith(rest, StringComparison.Ordinal)) return true;
        return (word == "invoke" ? GrowingInvoke : GrowingParameter).IsMatch(rest);
    }

    // The index of the invoke end tag that closes the block at text[pos:] (it starts with the invoke start tag),
    // Open while the text can still grow into a block, Broken for a malformed call, or null for prose. final: the
    // output has ended, so a block still open is prose before its first parameter tag and a malformed call after it.
    public static int? BlockEnd(string text, int pos, IReadOnlyDictionary<string, object?> definitions,
        WorkBudget budget, bool final = false)
    {
        var match = OpenTag.At(text, pos);
        if (!match.Success)
            return Growing(text[pos..], "invoke") && !final ? ToolFrame.Open : (int?)null;
        var strict = ToolFrame.StrictParameters(match.Groups[1].Value, definitions, budget);
        var index = match.Index + match.Length;
        int? prose = null;
        while (true)
        {
            index += Space.Match(text, index).Length;
            if (text.AsSpan(index).StartsWith(End, StringComparison.Ordinal)) return index;
            var parameter = ParameterTag.At(text, index);
            if (!parameter.Success)
            {
                var rest = text[index..];
                var canGrow = (End.StartsWith(rest, StringComparison.Ordinal) || Growing(rest, "parameter")) && !final;
                return canGrow ? ToolFrame.Open : prose;
            }
            prose = Broken;
            var pname = parameter.Groups[1].Value;
            int? close = null;
            if (strict is not null)
            {
                var (properties, root) = strict.Value;
                if (properties.ContainsKey(pname))
                    close = ToolFrame.ValueClose(text, parameter.Index + parameter.Length,
                        ToolFrame.RawString(properties[pname], root, budget));
            }
            close ??= text.IndexOf(ToolFrame.ParameterClose, parameter.Index + parameter.Length, StringComparison.Ordinal);
            if (close == ToolFrame.Open) return final ? Broken : ToolFrame.Open;
            index = close.Value + ToolFrame.ParameterClose.Length;
        }
    }
}