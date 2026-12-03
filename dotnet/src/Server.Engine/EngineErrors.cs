namespace Server.Engine;

// The engine spoke a line it could not (ProtocolError) or refused the request at startup
// (AdmissionRefused). Mirrors server/engine_messages.py.
public sealed class ProtocolError(string message) : Exception(message);

public sealed class AdmissionRefused(string message) : Exception(message);

public static class EngineMessages
{
    // RA-13: the engine's own error text names internal limits and goes to the server log only;
    // the client sees this generic message.
    public const string EngineRejected =
        "The engine rejected this request. The crucible_engine_error line in the server log has the cause.";
}
