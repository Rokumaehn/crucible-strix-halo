using System.Text;
using System.Text.Json;

namespace Server.Model;

// Hold possible stop prefixes so a stop sequence never leaks into streamed text. A faithful port of
// server/stop_sequences.py: per-pattern KMP prefix tables keep repeated-prefix input linear, and the
// filter returns only the text that is safe to emit (a trailing partial match is held back).
public static class StopSequences
{
    public const int MaxSequences = 4;
    public const int MaxSequenceBytes = 4096;

    // Validate the request's `stop` field: null -> none; a string -> one; a list of at most four
    // nonempty strings, each fitting 4096 UTF-8 bytes.
    public static IReadOnlyList<string> Validate(JsonElement? value)
    {
        if (value is null || value.Value.ValueKind == JsonValueKind.Null)
            return [];
        var values = new List<string>();
        var element = value.Value;
        if (element.ValueKind == JsonValueKind.String)
        {
            values.Add(element.GetString()!);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new ApiError("Each stop sequence must be nonempty text.", "stop");
                values.Add(item.GetString()!);
            }
        }
        else
        {
            throw new ApiError("stop must be text or a list of at most four strings.", "stop");
        }
        if (values.Count > MaxSequences)
            throw new ApiError("stop must be text or a list of at most four strings.", "stop");
        foreach (var item in values)
        {
            if (item.Length == 0)
                throw new ApiError("Each stop sequence must be nonempty text.", "stop");
            if (Encoding.UTF8.GetByteCount(item) > MaxSequenceBytes)
                throw new ApiError("Each stop sequence must fit 4096 UTF-8 bytes.", "stop");
        }
        return values;
    }

    internal static int[] PrefixTable(string pattern)
    {
        var table = new int[pattern.Length];
        var count = 0;
        for (var index = 1; index < pattern.Length; index++)
        {
            while (count != 0 && pattern[index] != pattern[count]) count = table[count - 1];
            if (pattern[index] == pattern[count]) count++;
            table[index] = count;
        }
        return table;
    }

    internal static int Advance(string pattern, int[] table, int count, char character)
    {
        while (count != 0 && character != pattern[count]) count = table[count - 1];
        return count + (character == pattern[count] ? 1 : 0);
    }
}

// The streaming stop filter. Feed decoded text as it arrives; it returns the safe prefix to emit and
// holds back any suffix that could still grow into a stop sequence. Once Stopped, Matched names the
// sequence that ended the reply (the one that starts first).
public sealed class StopFilter(IReadOnlyList<string> sequences)
{
    private readonly (string Pattern, int[] Table)[] _patterns =
        [.. sequences.Select(s => (s, StopSequences.PrefixTable(s)))];
    private readonly int[] _counts = new int[sequences.Count];
    private string _pending = "";

    public bool Stopped { get; private set; }
    public string? Matched { get; private set; }

    public string Feed(string text)
    {
        if (Stopped) return "";
        if (_patterns.Length == 0) return text;
        var value = _pending + text;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            var absolute = _pending.Length + index;
            for (var p = 0; p < _patterns.Length; p++)
                _counts[p] = StopSequences.Advance(_patterns[p].Pattern, _patterns[p].Table, _counts[p], character);

            var first = int.MaxValue;
            string? matched = null;
            for (var p = 0; p < _patterns.Length; p++)
            {
                if (_counts[p] != _patterns[p].Pattern.Length) continue;
                var start = absolute + 1 - _patterns[p].Pattern.Length;
                if (start < first) { first = start; matched = _patterns[p].Pattern; }
            }
            if (matched is not null)
            {
                Stopped = true;
                _pending = "";
                Matched = matched;
                return value[..first];
            }
        }
        var held = 0;
        foreach (var c in _counts) if (c > held) held = c;
        _pending = held > 0 ? value[^held..] : "";
        return held > 0 ? value[..^held] : value;
    }

    public string Flush()
    {
        var value = _pending;
        _pending = "";
        return value;
    }
}
