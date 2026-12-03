using System.Text.Json;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Drives GenerationDriver end-to-end against server/tests/fake_engine.py (no GPU): the payload it
// builds, the tokens it decodes, the stop-id handling, and the error mapping.
[Collection("engine-sequential")]
public class GenerationDriverTests
{
    private static readonly string[] FakeVars =
    [
        "FAKE_ENGINE_MODE", "FAKE_CONTEXT", "FAKE_DELAY", "FAKE_REQUEST_LOG", "FAKE_PIXEL_LOG",
        "FAKE_CHANGE_TOKEN", "FAKE_REJECT_TOKEN", "FAKE_REJECT_TEXT", "FAKE_LINE_LIMIT",
        "FAKE_NO_LINE_BYTES", "FAKE_NO_CACHE_TAIL", "FAKE_ABLATE_REQUEST",
    ];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !(dir.Name == "dotnet" && Directory.Exists(Path.Combine(dir.Parent!.FullName, "server"))))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.Parent!.FullName;
    }

    private static string PythonPath => Path.Combine(RepoRoot(), ".venv", "Scripts", "python.exe");
    private static string FakeEnginePath => Path.Combine(RepoRoot(), "server", "tests", "fake_engine.py");

    private static void SetFakeEnv(Dictionary<string, string?> vars)
    {
        foreach (var name in FakeVars) Environment.SetEnvironmentVariable(name, null);
        foreach (var (name, value) in vars) Environment.SetEnvironmentVariable(name, value);
    }

    private static Request Chat(string json)
    {
        var doc = JsonDocument.Parse(json);
        return RequestValidator.ValidateChat(doc.RootElement, "qwen");
    }

    [Fact]
    public async Task Complete_Decodes_Tokens_And_Reports_Usage()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0" });
        using var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: 32);
        using var tokenizer = new ModelTokenizer(
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json",
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja");
        var driver = new GenerationDriver(backend, tokenizer);

        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""");
        var result = await driver.CompleteAsync(request, [1, 2, 3]);

        Assert.Equal([4, 5, 6, 7, 8], result.Ids);
        Assert.Equal(5, result.CompletionTokens);
        Assert.Equal(3, result.PromptTokens);
        Assert.Equal("length", result.FinishReason);
        Assert.Equal(tokenizer.Tokenizer.Decode([4, 5, 6, 7, 8]), result.Content);
    }

    [Fact]
    public async Task End_Of_Turn_Id_Ends_Generation_And_Is_Not_Decoded()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0" });
        using var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: 32);
        using var tokenizer = new ModelTokenizer(
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json",
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja");
        var driver = new GenerationDriver(backend, tokenizer);

        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""");
        var result = await driver.CompleteAsync(request, [QwenIds.ImStart]); // next token is im_end (a stop id)

        Assert.Equal([QwenIds.ImEnd], result.Ids);
        Assert.Equal(1, result.CompletionTokens);
        Assert.Equal("", result.Content);
    }

    [Fact]
    public async Task Engine_Error_Maps_To_ApiError()
    {
        SetFakeEnv(new() { ["FAKE_CONTEXT"] = "32", ["FAKE_DELAY"] = "0", ["FAKE_REJECT_TOKEN"] = "3" });
        using var backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: 32);
        using var tokenizer = new ModelTokenizer(
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json",
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja");
        var driver = new GenerationDriver(backend, tokenizer);

        var request = Chat("""{"messages":[{"role":"user","content":"hi"}],"max_tokens":5}""");
        var error = await Assert.ThrowsAsync<ApiError>(() => driver.CompleteAsync(request, [1, 2, 3]));
        Assert.Equal(EngineMessages.EngineRejected, error.Message);
    }
}
