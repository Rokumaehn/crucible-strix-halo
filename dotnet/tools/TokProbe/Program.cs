using System.Text;
using System.Text.Json;
using Tokenizers.DotNet;

var tokPath = args.Length > 0 ? args[0] : @"C:\qwen\tokenizer.json";
var samplesPath = args.Length > 1 ? args[1] : @"samples.json";
var outPath = args.Length > 2 ? args[2] : "cs.json";
Console.Error.WriteLine($"args: [{string.Join("] [", args)}]");
var text = File.ReadAllText(samplesPath);
Console.Error.WriteLine($"samples chars={text.Length} head={text.Substring(0, Math.Min(24, text.Length)).Replace("\n", "\\n")}");
var samples = JsonSerializer.Deserialize<List<string>>(text)!;

using var tok = new Tokenizer(tokPath);
Console.Error.WriteLine($"tokenizer version: {tok.GetVersion()}");

var results = new List<object>();
foreach (var s in samples)
{
    try
    {
        var ids = tok.Encode(s);
        var roundtrip = tok.Decode(ids);
        results.Add(new { s, ids = ids.Select(i => (long)i).ToArray(), roundtrip });
    }
    catch (Exception e)
    {
        results.Add(new { s, error = e.Message });
    }
}
File.WriteAllText(outPath, JsonSerializer.Serialize(results), new UTF8Encoding(false));
Console.Error.WriteLine($"wrote {results.Count} results to {outPath}");
