using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// The streaming decoder must reproduce a full Decode token-by-token (this is what SSE deltas
// rely on): concatenating every Step plus a final Flush equals Decode of the whole id list.
public class IncrementalDecoderTests
{
    private static string ParityDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !(dir.Name == "dotnet" && Directory.Exists(Path.Combine(dir.FullName, "tools", "parity"))))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "tools", "parity");
    }

    private static string TokenizerPath() =>
        Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json";

    [Fact]
    public void Streaming_Matches_Full_Decode()
    {
        var dir = ParityDir();
        var expected = JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(Path.Combine(dir, "py.json")))!;
        using var tok = new QwenTokenizer(TokenizerPath());
        foreach (var entry in expected)
        {
            var decoder = new IncrementalDecoder(tok.Json);
            var sb = new StringBuilder();
            foreach (var id in entry.Ids) sb.Append(decoder.Step(id));
            sb.Append(decoder.Flush());
            Assert.Equal(entry.Roundtrip, sb.ToString());
        }
    }

    private sealed record Entry(
        [property: JsonPropertyName("s")] string S,
        [property: JsonPropertyName("ids")] int[] Ids,
        [property: JsonPropertyName("ids_special")] int[] IdsSpecial,
        [property: JsonPropertyName("roundtrip")] string Roundtrip);
}
