using System.Text.Json;

namespace Server.Engine;

// The parsed and validated engine "ready" handshake. Parse throws ProtocolError on a malformed
// ready and AdmissionRefused when the engine refuses the request at startup. Mirrors
// EngineBackend._validate_ready / _ready_model in server/backend.py.
public sealed record ReadyInfo(
    int Context,
    ModelInfo Model,
    int? LineBytes,
    bool CacheTail,
    bool ConstraintReady,
    bool PingOp,
    bool AblateRequest);

public static class ReadyInfoParser
{
    public static ReadyInfo Parse(JsonElement ready, int expectedContext, IReadOnlyList<int> stopIds)
    {
        if (ready.ValueKind != JsonValueKind.Object)
            throw new ProtocolError("The engine did not return a valid ready event.");

        if (GetString(ready, "event") == "admission_refused" && TryGetString(ready, "error", out var refusal))
            throw new AdmissionRefused(refusal!);

        if (GetString(ready, "event") != "ready" || GetInt(ready, "context") != expectedContext)
            throw new ProtocolError("The engine did not return a valid ready event.");

        var cacheTail = ready.TryGetProperty("cache_tail", out var ct) && ct.ValueKind == JsonValueKind.True;
        var constraint = GetInt(ready, "constraint") == 1;
        var ping = ready.TryGetProperty("ping", out var pg) && pg.ValueKind == JsonValueKind.True;
        var ablate = GetInt(ready, "ablate_request") == 1;

        int? lineBytes = null;
        if (ready.TryGetProperty("line_bytes", out var lb))
        {
            if (lb.ValueKind != JsonValueKind.Number || !lb.TryGetInt32(out var value) ||
                value < EngineConstants.LineBytesLow || value > EngineConstants.LineBytesHigh)
                throw new ProtocolError("The engine did not return a valid line limit.");
            lineBytes = value;
        }

        var model = ready.TryGetProperty("model", out var modelEl)
            ? ParseModel(modelEl, stopIds)
            : ModelInfo.Legacy;

        return new ReadyInfo(expectedContext, model, lineBytes, cacheTail, constraint, ping, ablate);
    }

    internal static ModelInfo ParseModel(JsonElement fields, IReadOnlyList<int> stopIds)
    {
        if (fields.ValueKind != JsonValueKind.Object)
            throw new ProtocolError("The engine did not return valid model fields.");
        var expected = new HashSet<string>(StringComparer.Ordinal) { "arch", "vocab", "eos", "layers", "hidden" };
        var present = fields.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (!present.SetEquals(expected))
            throw new ProtocolError("The engine did not return valid model fields.");

        if (fields.GetProperty("arch").ValueKind != JsonValueKind.String)
            throw new ProtocolError("The engine did not return valid model fields.");
        var arch = fields.GetProperty("arch").GetString()!;
        var vocab = PositiveInt(fields, "vocab");
        var layers = PositiveInt(fields, "layers");
        var hidden = PositiveInt(fields, "hidden");
        if (!fields.GetProperty("eos").TryGetInt32(out var eos))
            throw new ProtocolError("The engine did not return valid model fields.");
        // The server stops on the family's stop ids, so the engine's EOS must be one of them.
        if (eos < 0 || eos >= vocab || !stopIds.Contains(eos))
            throw new ProtocolError("The engine did not return valid model fields.");
        return new ModelInfo(arch, vocab, eos, layers, hidden);
    }

    private static int PositiveInt(JsonElement obj, string name)
    {
        if (!obj.GetProperty(name).TryGetInt32(out var value) || value < 1)
            throw new ProtocolError("The engine did not return valid model fields.");
        return value;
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
