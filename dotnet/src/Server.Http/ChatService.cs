using System.Runtime.CompilerServices;
using System.Text.Json;
using Server.Model;
using Server.Tokens;

namespace Server.Http;

// Orchestrates one request: encode the prompt, drive the engine, and build the OpenAI response (core
// of server/http.py + response.py). ASP.NET-free so it is testable without a host.
public sealed class ChatService(ModelTokenizer tokenizer, GenerationDriver driver, string model)
{
    public string Model { get; } = model;

    // Encode the prompt. Runs before any response bytes are sent, so a template or context error
    // surfaces as a normal HTTP error (not a half-open stream).
    public int[] Prepare(Request request) => tokenizer.Encode(request);

    public async Task<Dictionary<string, object?>> CompleteAsync(Request request, int[] ids, CancellationToken ct = default)
    {
        var result = await driver.CompleteAsync(request, ids, ct).ConfigureAwait(false);
        return ResponseBuilder.NonStream(ResponseBuilder.NewId(request.Kind), ResponseBuilder.Created(), Model, request, result);
    }

    // The SSE frames for a streaming request, each a complete "data: ...\n\n" line, ending with
    // "data: [DONE]\n\n".
    public async IAsyncEnumerable<string> StreamFramesAsync(Request request, int[] ids, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var id = ResponseBuilder.NewId(request.Kind);
        var created = ResponseBuilder.Created();
        CompletionResult? result = null;

        if (request.Kind == "chat")
            yield return Frame(ResponseBuilder.StartChunk(id, created, Model, request));

        await foreach (var update in driver.StreamAsync(request, ids, ct).ConfigureAwait(false))
        {
            if (update.Delta is { } delta)
                yield return Frame(ResponseBuilder.ContentChunk(id, created, Model, request, delta.Text, delta.TokenId));
            else if (update.Done is { } done)
                result = done;
        }

        if (result is null) throw new ApiError("The engine ended without a result.", status: 500);
        yield return Frame(ResponseBuilder.FinishChunk(id, created, Model, request, result));
        if (request.IncludeUsage) yield return Frame(ResponseBuilder.UsageChunk(id, created, Model, request, result));
        yield return "data: [DONE]\n\n";
    }

    private static string Frame(Dictionary<string, object?> body) => "data: " + JsonSerializer.Serialize(body) + "\n\n";
}
