using System.Text.Json;
using System.Text.Json.Serialization;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Validates Server.Tokens against the Python HF-tokenizers oracle (dotnet/tools/parity).
// Encode parity proves the Rust backend matches HF; decode parity proves our ByteLevel decoder
// reproduces HF decode(skip_special_tokens=false).
public class TokenizerParityTests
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
    public void Encode_And_Decode_Match_Oracle()
    {
        var dir = ParityDir();
        var samples = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(dir, "samples.json")))!;
        var expected = JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(Path.Combine(dir, "py.json")))!;
        Assert.Equal(samples.Length, expected.Length);

        using var tok = new QwenTokenizer(TokenizerPath());
        for (var i = 0; i < samples.Length; i++)
        {
            Assert.Equal(expected[i].Ids, tok.Encode(samples[i]));
            Assert.Equal(expected[i].Roundtrip, tok.Decode(expected[i].Ids));
        }
    }

    [Fact]
    public void Special_Token_Ids_Are_Asserted()
    {
        using var tok = new QwenTokenizer(TokenizerPath());
        Assert.Equal(248044, tok.EndOfTextId);
        Assert.Equal(248045, tok.ImStartId);
        Assert.Equal(248046, tok.ImEndId);
        Assert.Equal(248058, tok.ToolCallId);
        Assert.Equal(248059, tok.ToolCallEndId);
        Assert.Equal(248068, tok.ThinkStartId);
        Assert.Equal(248069, tok.ThinkEndId);
    }

    private sealed record Entry(
        [property: JsonPropertyName("s")] string S,
        [property: JsonPropertyName("ids")] int[] Ids,
        [property: JsonPropertyName("ids_special")] int[] IdsSpecial,
        [property: JsonPropertyName("roundtrip")] string Roundtrip);
}
