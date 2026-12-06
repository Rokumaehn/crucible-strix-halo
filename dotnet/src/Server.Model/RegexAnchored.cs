using System.Text.RegularExpressions;

namespace Server.Model;

// Python's pattern.match(text, pos) matches only at pos; .NET's Regex.Match(text, pos) searches from pos onward and
// reports wherever it hits. The tag scanners of server/tool_frame.py and server/tool_invoke.py depend on the anchored
// form (text that holds a tag later is prose, not a tag), so they match through this helper: a hit past pos is no hit.
internal static class RegexAnchored
{
    public static Match At(this Regex regex, string text, int pos)
    {
        var match = regex.Match(text, pos);
        return match.Success && match.Index == pos ? match : Match.Empty;
    }
}