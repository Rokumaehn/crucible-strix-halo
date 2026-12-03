using System.Text;

namespace Server.Tokens;

// Qwen tokenizer. Encoding runs through the Rust tokenizers engine (via Tokenizers.DotNet) for
// exact ID parity; decoding is our own ByteLevel implementation because the binding's Decode
// skips special tokens, whereas the server decodes with skip_special_tokens=false and handles
// special tokens itself.
public sealed class QwenTokenizer : IDisposable
{
    private readonly Tokenizers.DotNet.Tokenizer _lib;

    public TokenizerJson Json { get; }

    // Qwen special-token ids (asserted on load; see server/tokenization.py).
    public int EndOfTextId { get; private set; }
    public int ImStartId { get; private set; }
    public int ImEndId { get; private set; }
    public int ToolCallId { get; private set; }
    public int ToolCallEndId { get; private set; }
    public int ThinkStartId { get; private set; }
    public int ThinkEndId { get; private set; }

    public QwenTokenizer(string tokenizerJsonPath)
    {
        Json = TokenizerJson.Load(tokenizerJsonPath);
        _lib = new Tokenizers.DotNet.Tokenizer(tokenizerJsonPath);
        AssertSpecialIds();
    }

    private void AssertSpecialIds()
    {
        EndOfTextId = RequireId("<|endoftext|>", 248044);
        ImStartId = RequireId("<|im_start|>", 248045);
        ImEndId = RequireId("<|im_end|>", 248046);
        ToolCallId = RequireId("<tool_call>", 248058);
        ToolCallEndId = RequireId("<\u002ftool_call>", 248059);
        ThinkStartId = RequireId("<think>", 248068);
        ThinkEndId = RequireId("<\u002fthink>", 248069);
    }

    private int RequireId(string token, int expected)
    {
        var id = TokenToId(token) ?? throw new InvalidOperationException($"tokenizer.json is missing special token {token}");
        if (id != expected)
            throw new InvalidOperationException($"unexpected id for {token}: got {id}, expected {expected} (wrong checkpoint?)");
        return id;
    }

    // Encode text to token ids (no added special tokens; matches HF add_special_tokens=false).
    public int[] Encode(string text)
    {
        var ids = _lib.Encode(text);
        var result = new int[ids.Length];
        for (var i = 0; i < ids.Length; i++) result[i] = (int)ids[i];
        return result;
    }

    // Decode ids to text, keeping special tokens (skip_special_tokens=false equivalent).
    public string Decode(IEnumerable<int> ids)
    {
        var bytes = new List<byte>();
        foreach (var id in ids)
        {
            if (Json.AddedContent.TryGetValue(id, out var content))
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(content));
            }
            else if (Json.IdToToken.TryGetValue(id, out var token))
            {
                foreach (var ch in token) bytes.Add(ByteLevel.ByteDecoder[ch]);
            }
        }
        return DecodeUtf8Replace(bytes);
    }

    public int? TokenToId(string token) => Json.TokenToId.TryGetValue(token, out var id) ? id : null;
    public string? IdToToken(int id) => Json.IdToToken.TryGetValue(id, out var token) ? token : null;

    private static string DecodeUtf8Replace(List<byte> bytes)
    {
        // HF errors="replace": invalid byte sequences become U+FFFD. Encoding.UTF8's default
        // decoder fallback emits U+FFFD, matching for the valid-UTF-8 inputs the server sees.
        if (bytes.Count == 0) return string.Empty;
        var array = new byte[bytes.Count];
        bytes.CopyTo(array);
        return Encoding.UTF8.GetString(array);
    }

    public void Dispose() => _lib.Dispose();
}
