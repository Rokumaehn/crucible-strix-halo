using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Server.Engine;
using Server.Http;
using Server.Tokens;
using Xunit;

namespace Server.Tests;

// Exercises the ASP.NET pipeline (Program.cs): routing, JSON body parsing, the OpenAI body/SSE
// shapes, error mapping, and the no-engine 503 - all against server/tests/fake_engine.py (no GPU).
[Collection("engine-sequential")]
public class HttpHostTests : IDisposable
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

    private readonly SerialEngineBackend _backend;
    private readonly ModelTokenizer _tokenizer;
    private readonly WebApplicationFactory<Program> _factory;

    public HttpHostTests()
    {
        Environment.SetEnvironmentVariable("CRUCIBLE_CKPT", null); // the app itself starts with no engine
        foreach (var name in FakeVars) Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("FAKE_CONTEXT", "256");
        Environment.SetEnvironmentVariable("FAKE_DELAY", "0");

        _backend = new SerialEngineBackend(new EngineLaunch(PythonPath, [FakeEnginePath]), "ckpt", context: 256);
        _tokenizer = new ModelTokenizer(
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? @"C:\qwen\tokenizer.json",
            Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? @"C:\qwen\chat_template.jinja");
        var service = new ChatService(_tokenizer, new GenerationDriver(_backend, _tokenizer), "qwen");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services => services.AddSingleton(service)));
    }

    public void Dispose() { _factory.Dispose(); _backend.Dispose(); _tokenizer.Dispose(); }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Health_Returns_Ok()
    {
        var response = await _factory.CreateClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_NonStream_Returns_OpenAI_Body()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/v1/chat/completions",
            Json("""{"model":"qwen","messages":[{"role":"user","content":"hi"}],"max_tokens":4}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("chat.completion", body.RootElement.GetProperty("object").GetString());
        Assert.Equal("length", body.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public async Task Chat_Stream_Returns_Sse_Frames()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/v1/chat/completions",
            Json("""{"model":"qwen","messages":[{"role":"user","content":"hi"}],"max_tokens":3,"stream":true}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("data: ", text);
        Assert.EndsWith("data: [DONE]\n\n", text);
    }

    [Fact]
    public async Task Completion_NonStream_Returns_Text_Body()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/v1/completions",
            Json("""{"model":"qwen","prompt":"hi","max_tokens":4}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("text_completion", body.RootElement.GetProperty("object").GetString());
    }

    [Fact]
    public async Task Invalid_Json_Returns_400()
    {
        var response = await _factory.CreateClient().PostAsync("/v1/chat/completions", Json("not json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_Model_Returns_404()
    {
        var response = await _factory.CreateClient().PostAsync("/v1/chat/completions",
            Json("""{"model":"llama","messages":[{"role":"user","content":"hi"}]}"""));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("not_found_error", body.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Unknown_Field_Returns_400()
    {
        var response = await _factory.CreateClient().PostAsync("/v1/chat/completions",
            Json("""{"messages":[{"role":"user","content":"hi"}],"bogus":1}"""));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task No_Engine_Returns_503()
    {
        using var bare = new WebApplicationFactory<Program>(); // CRUCIBLE_CKPT unset -> no service registered
        var response = await bare.CreateClient().PostAsync("/v1/chat/completions",
            Json("""{"messages":[{"role":"user","content":"hi"}]}"""));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
