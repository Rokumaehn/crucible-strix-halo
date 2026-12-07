using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Server.Engine;
using Server.Http;
using Server.Model;
using Server.Tokens;

var builder = WebApplication.CreateBuilder(args);
var url = Environment.GetEnvironmentVariable("CRUCIBLE_URL") ?? "http://0.0.0.0:8790";
builder.WebHost.UseUrls(url);

var (service, engine, startupError) = BuildService();
if (service is not null) builder.Services.AddSingleton<ChatService>(service);
var app = builder.Build();

if (service is null)
{
    app.Logger.LogWarning(startupError, "No engine loaded; endpoints return 503. Set CRUCIBLE_CKPT to enable generation.");
}
else
{
    app.Logger.LogInformation("Engine ready: model {Model}, context {Context}. Listening on {Url}.", service.Model, engine!.Context, url);
    var backend = engine; // DI does not dispose instance-registered singletons: free the engine on Ctrl+C.
    app.Lifetime.ApplicationStopping.Register(() => backend.Dispose());
}

app.MapGet("/health", () => Results.Text("ok"));

app.MapPost("/v1/chat/completions", (HttpContext http) =>
    HandleAsync(http, http.RequestServices.GetService<ChatService>(), chat: true));
app.MapPost("/v1/completions", (HttpContext http) =>
    HandleAsync(http, http.RequestServices.GetService<ChatService>(), chat: false));

app.Run();

static async Task HandleAsync(HttpContext http, ChatService? service, bool chat)
{
    if (service is null)
    {
        await WriteErrorAsync(http, 503, "The server has no engine loaded.");
        return;
    }

    JsonDocument document;
    try
    {
        document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
    }
    catch (JsonException)
    {
        await WriteErrorAsync(http, 400, "The request must be a JSON object.");
        return;
    }

    using (document)
    {
        var started = false;
        try
        {
            var validated = chat
                ? RequestValidator.ValidateChat(document.RootElement, service.Model)
                : RequestValidator.ValidateCompletion(document.RootElement, service.Model);
            var plan = service.Prepare(validated); // encode before any bytes go out
            var request = plan.Request;             // the effective request: fitted count, thinking skip
            var ids = plan.Ids;

            if (!request.Stream)
            {
                var body = await service.CompleteAsync(request, ids, http.RequestAborted);
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync(JsonSerializer.Serialize(body), http.RequestAborted);
                return;
            }

            started = true;
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            await foreach (var frame in service.StreamFramesAsync(request, ids, http.RequestAborted))
                await http.Response.WriteAsync(frame, http.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // the client disconnected
        }
        catch (ApiError error) when (!started)
        {
            await WriteErrorAsync(http, error.Status, error.Message, error.Param, error.Code);
        }
        catch (RequestTooLargeException error) when (!started)
        {
            await WriteErrorAsync(http, 413, error.Message);
        }
        catch (ProtocolError error) when (!started)
        {
            await WriteErrorAsync(http, 503, error.Message);
        }
    }
}

static Task WriteErrorAsync(HttpContext http, int status, string message, string? param = null, string? code = null)
{
    if (http.Response.HasStarted) return Task.CompletedTask;
    http.Response.StatusCode = status;
    http.Response.ContentType = "application/json";
    var body = new Dictionary<string, object?>
    {
        ["error"] = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["type"] = ErrorType(status),
            ["param"] = param,
            ["code"] = code,
        },
    };
    return http.Response.WriteAsync(JsonSerializer.Serialize(body));
}

static string ErrorType(int status) => status switch
{
    404 => "not_found_error",
    >= 500 => "server_error",
    _ => "invalid_request_error",
};

static (ChatService? Service, SerialEngineBackend? Engine, Exception? Error) BuildService()
{
    var checkpoint = Environment.GetEnvironmentVariable("CRUCIBLE_CKPT");
    if (string.IsNullOrEmpty(checkpoint)) return (null, null, null);
    try
    {
        var executable = Environment.GetEnvironmentVariable("CRUCIBLE_EXE") ?? "crucible";
        var context = int.Parse(Environment.GetEnvironmentVariable("CRUCIBLE_CTX") ?? "262144");
        var model = Environment.GetEnvironmentVariable("CRUCIBLE_MODEL") ?? "qwen";
        var tokenizerPath = Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TOKENIZER") ?? Path.Combine(checkpoint, "tokenizer.json");
        var templatePath = Environment.GetEnvironmentVariable("CRUCIBLE_QWEN_TEMPLATE") ?? Path.Combine(checkpoint, "chat_template.jinja");

        var launch = new EngineLaunch(executable, [], StderrSink: WriteEngineLog);
        var tokenizer = new ModelTokenizer(tokenizerPath, templatePath);
        var backend = new SerialEngineBackend(launch, checkpoint, context);
        // serve --end-of-turn-guard (default on): an end-of-turn token inside the reasoning or an open
        // tool call is written as its text and the reply goes on in a continuation job.
        var guard = (Environment.GetEnvironmentVariable("CRUCIBLE_END_OF_TURN_GUARD") ?? "on")
            .Trim().ToLowerInvariant() != "off";
        var driver = new GenerationDriver(backend, tokenizer, endOfTurnGuard: guard);
        return (new ChatService(tokenizer, driver, model), backend, null);
    }
    catch (Exception error)
    {
        return (null, null, error);
    }
}

// The engine's stderr is its log; mirror the Python server by forwarding it to our stderr (RA-13:
// engine text is log-only and never reaches a client response).
static void WriteEngineLog(string line)
{
    Console.Error.WriteLine("[engine] " + line);
    Console.Error.Flush();
}

public partial class Program;
