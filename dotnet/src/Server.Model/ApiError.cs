namespace Server.Model;

// A client-facing request error. Maps to an OpenAI-style error body: {error:{message,type,param,code}}.
// Mirrors server/api.py ApiError. Status is the HTTP code; Param is the offending field; Code is an
// optional machine-readable code. The client only ever sees Message.
public sealed class ApiError(string message, string? param = null, int status = 400, string? code = null)
    : Exception(message)
{
    public string? Param { get; } = param;
    public int Status { get; } = status;
    public string? Code { get; } = code;
}
