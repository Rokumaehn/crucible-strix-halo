using System.Text.Json;

namespace Server.Tokens;

/// <summary>
/// The parts of a HuggingFace <c>tokenizer.json</c> we need on top of the Rust encode backend:
/// the token&lt;-&gt;id maps and the added/special tokens (which the backend matches but does not
/// expose by id). The BPE vocab and the added-token table are disjoint id ranges.
/// </summary>
public sealed class TokenizerJson
{
    public required Dictionary<string, int> TokenToId { get; init; }
    public required Dictionary<int, string> IdToToken { get; init; }
    /// <summary>id -> literal content for added/special tokens (decoded verbatim, not via ByteLevel).</summary>
    public required Dictionary<int, string> AddedContent { get; init; }

    public static TokenizerJson Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;

        var tokenToId = new Dictionary<string, int>();
        var idToToken = new Dictionary<int, string>();
        var vocab = root.GetProperty("model").GetProperty("vocab");
        foreach (var prop in vocab.EnumerateObject())
        {
            var id = prop.Value.GetInt32();
            tokenToId[prop.Name] = id;
            idToToken[id] = prop.Name;
        }

        var addedContent = new Dictionary<int, string>();
        if (root.TryGetProperty("added_tokens", out var added))
        {
            foreach (var entry in added.EnumerateArray())
            {
                var id = entry.GetProperty("id").GetInt32();
                var content = entry.GetProperty("content").GetString()!;
                addedContent[id] = content;
                tokenToId[content] = id;
                idToToken[id] = content;
            }
        }

        return new TokenizerJson
        {
            TokenToId = tokenToId,
            IdToToken = idToToken,
            AddedContent = addedContent,
        };
    }
}
