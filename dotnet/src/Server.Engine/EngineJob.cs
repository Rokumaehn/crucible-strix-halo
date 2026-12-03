using System.Threading.Channels;
using System.Text.Json;

namespace Server.Engine;

// One submitted request. The worker writes Payload to the engine and copies the engine's
// token/done/error events into Events; the HTTP layer reads Events. Cancel signals the server is
// no longer interested (the serial engine cannot be interrupted mid-request, so the worker keeps
// draining the engine but stops delivering).
public sealed class EngineJob
{
    public required IReadOnlyDictionary<string, object?> Payload { get; init; }

    public Channel<JsonElement> Events { get; } =
        Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.Wait });

    public CancellationTokenSource Cancel { get; } = new();

    public bool IsCancelled => Cancel.IsCancellationRequested;
}
