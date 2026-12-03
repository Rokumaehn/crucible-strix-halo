namespace Server.Tokens;

/// <summary>
/// The HuggingFace ByteLevel alphabet. Each raw byte 0..255 is mapped to a printable Unicode
/// character so BPE can operate on text; decoding inverts that map back to bytes before UTF-8
/// decoding. This is the inverse of HF's <c>bytes_to_unicode()</c>.
/// </summary>
internal static class ByteLevel
{
    /// <summary>Visible-byte character -> original byte (the decoder direction).</summary>
    public static readonly IReadOnlyDictionary<char, byte> ByteDecoder = BuildDecoder();

    private static Dictionary<char, byte> BuildDecoder()
    {
        var bs = new List<int>();
        for (var b = '!'; b <= '~'; b++) bs.Add(b);
        for (var b = '¡'; b <= '¬'; b++) bs.Add(b);
        for (var b = '®'; b <= 'ÿ'; b++) bs.Add(b);
        var cs = new List<int>(bs);
        var n = 0;
        for (var b = 0; b < 256; b++)
        {
            if (bs.Contains(b)) continue;
            bs.Add(b);
            cs.Add(256 + n);
            n++;
        }
        var map = new Dictionary<char, byte>(bs.Count);
        for (var i = 0; i < bs.Count; i++) map[(char)cs[i]] = (byte)bs[i];
        return map;
    }
}
