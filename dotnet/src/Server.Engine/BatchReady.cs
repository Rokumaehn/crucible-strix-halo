using System.Text.Json;

namespace Server.Engine;

// The parsed and validated batch "ready" handshake (protocol batch-v1). Parse throws ProtocolError
// on a malformed ready and AdmissionRefused when the engine refuses the request at startup.
// Mirrors BatchedEngineBackend._validate_ready in server/batch_backend.py (core fields only).
public sealed record BatchReady(
    int Context,
    int Streams,
    int PrefillRows,
    int[] SlotContexts,
    ModelInfo Model,
    int? LineBytes,
    bool CacheTail,
    bool PingOp,
    bool StateDisk);

public static class BatchReadyParser
{
    public static BatchReady Parse(JsonElement ready, int expectedContext, int expectedStreams,
        IReadOnlyList<int> stopIds)
    {
        if (ready.ValueKind != JsonValueKind.Object)
            throw new ProtocolError("The engine did not return a valid ready event.");

        if (GetString(ready, "event") == "admission_refused" && TryGetString(ready, "error", out var refusal))
            throw new AdmissionRefused(refusal!);

        if (GetString(ready, "event") != "ready" || GetInt(ready, "context") != expectedContext)
            throw new ProtocolError("The engine did not return a valid ready event.");
        if (GetString(ready, "protocol") != "batch-v1" || GetInt(ready, "streams") != expectedStreams)
            throw new ProtocolError("The engine did not return the selected batch protocol.");

        var rows = GetInt(ready, "prefill_rows");
        if (rows is null || rows < 0 || rows > 4096)
            throw new ProtocolError("The engine did not return the selected prefill grid.");

        if (!ready.TryGetProperty("slot_contexts", out var slots) || slots.ValueKind != JsonValueKind.Array ||
            slots.GetArrayLength() != expectedStreams)
            throw new ProtocolError("The engine did not return the selected slot contexts.");
        var slotContexts = new int[expectedStreams];
        var index = 0;
        foreach (var slot in slots.EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.Number || !slot.TryGetInt32(out var value) || value < 1)
                throw new ProtocolError("The engine did not return the selected slot contexts.");
            slotContexts[index++] = value;
        }

        int? lineBytes = null;
        if (ready.TryGetProperty("line_bytes", out var lb))
        {
            if (lb.ValueKind != JsonValueKind.Number || !lb.TryGetInt32(out var value) ||
                value < EngineConstants.LineBytesLow || value > EngineConstants.LineBytesHigh)
                throw new ProtocolError("The engine did not return a valid line limit.");
            lineBytes = value;
        }

        var model = ready.TryGetProperty("model", out var modelEl)
            ? ReadyInfoParser.ParseModel(modelEl, stopIds)
            : ModelInfo.Legacy;

        var cacheTail = ready.TryGetProperty("cache_tail", out var ct) && ct.ValueKind == JsonValueKind.True;
        var ping = ready.TryGetProperty("ping", out var pg) && pg.ValueKind == JsonValueKind.True;
        var stateDisk = ready.TryGetProperty("state_disk", out var sd) && sd.ValueKind == JsonValueKind.True;

        return new BatchReady(expectedContext, expectedStreams, rows.Value, slotContexts, model,
            lineBytes, cacheTail, ping, stateDisk);
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool TryGetString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String)
        {
            value = p.GetString();
            return true;
        }
        return false;
    }

    private static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;
}
