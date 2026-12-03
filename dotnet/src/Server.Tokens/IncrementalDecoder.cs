using System.Text;

namespace Server.Tokens;

// Streaming ByteLevel decoder (replaces tokenizers.decoders.DecodeStream with
// skip_special_tokens=false). Emits text token-by-token, holding back an incomplete trailing
// UTF-8 sequence so a code point split across two tokens is never emitted half-decoded. The
// concatenation of Step(..) calls plus a final Flush equals a single full Decode.
public sealed class IncrementalDecoder
{
    private readonly TokenizerJson _json;
    private readonly List<byte> _pending = new();

    public IncrementalDecoder(TokenizerJson json) => _json = json;

    public string Step(int id)
    {
        if (_json.AddedContent.TryGetValue(id, out var content))
        {
            _pending.AddRange(Encoding.UTF8.GetBytes(content));
        }
        else if (_json.IdToToken.TryGetValue(id, out var token))
        {
            foreach (var ch in token) _pending.Add(ByteLevel.ByteDecoder[ch]);
        }
        return EmitReady();
    }

    public string Flush()
    {
        if (_pending.Count == 0) return string.Empty;
        var array = _pending.ToArray();
        _pending.Clear();
        return Encoding.UTF8.GetString(array);
    }

    private string EmitReady()
    {
        var consumed = Utf8CompletePrefix(_pending);
        if (consumed == 0) return string.Empty;
        var array = new byte[consumed];
        _pending.CopyTo(0, array, 0, consumed);
        _pending.RemoveRange(0, consumed);
        return Encoding.UTF8.GetString(array);
    }

    // Length of the longest prefix that is complete UTF-8; an incomplete trailing multi-byte
    // sequence is held back for the next token.
    private static int Utf8CompletePrefix(List<byte> bytes)
    {
        var n = bytes.Count;
        var i = n;
        while (i > 0 && (bytes[i - 1] & 0xC0) == 0x80) i--; // skip trailing continuation bytes
        if (i == 0) return n;
        var lead = bytes[i - 1];
        var expected = (lead & 0x80) == 0 ? 1
            : (lead & 0xE0) == 0xC0 ? 2
            : (lead & 0xF0) == 0xE0 ? 3
            : (lead & 0xF8) == 0xF0 ? 4
            : n; // invalid lead byte: emit all (decoder emits U+FFFD)
        var have = n - (i - 1);
        return have < expected ? i - 1 : n;
    }
}
