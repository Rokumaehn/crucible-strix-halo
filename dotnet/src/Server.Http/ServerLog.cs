using System.Text.Json;

namespace Server.Http;

// The server-log lines of a finished turn (server/metrics.py): one JSON object per line on stderr, for
// log collectors. Always on; never part of a response. M4.4 lands the three lines the tool stack and
// the end-of-turn guard write; the rest of the metrics parity (crucible_turn/decode/error, draft stats,
// timings) comes with the observability milestone (M4.11), which moves this to Server.Observability.
//
// request_id is null until the batch scheduler names jobs (M4.10); client_request_id (the gateway
// header) comes with hosting (M4.6); constraint_violation with structured output (M4.5). Counts and
// fixed reason codes only - never model text or a parameter name or value.
public static class ServerLog
{
    // The sink each line goes to (metrics.emit writes stderr). Tests capture by swapping it; the
    // assembly runs sequentially, so the swap is safe. A log write must never stop a request.
    public static Action<string>? Emit;

    public static void Line(string line)
    {
        try
        {
            (Emit ?? Default)(line);
        }
        catch (Exception) when (Emit is null)
        {
            // A log write must never stop the worker.
        }
    }

    private static void Default(string line)
    {
        Console.Error.WriteLine(line);
        Console.Error.Flush();
    }

    // Output that did not parse as valid tool calls went back as content (counts and a fixed reason
    // code only). metrics.fallback_line.
    public static string FallbackLine(int completionTokens, bool streamed, string? invalid)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["request_id"] = null,
            ["status"] = 200,
            ["streamed"] = streamed,
            ["error"] = "tool_call_fallback",
            ["completion_tokens"] = completionTokens,
        };
        if (invalid is not null) fields["invalid"] = invalid;
        return "crucible_error " + Json(fields);
    }

    // Tool calls that went out with a schema-only failure (ToolOutput.Unchecked): fixed reason codes
    // and counts. Not an error: the client checks the call and the model gets the error.
    // metrics.tool_pass_line.
    public static string ToolPassLine(bool streamed, int calls, IReadOnlyList<string> reasons) =>
        "crucible_tool_pass " + Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["request_id"] = null,
            ["streamed"] = streamed,
            ["calls"] = calls,
            ["reasons"] = reasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
        });

    // The end-of-turn guard wrote an end-of-turn token as text: where it was ("reasoning" or
    // "tool_call"), the reply's output count after the text, and the count kept there so far.
    // metrics.end_of_turn_kept_line.
    public static string EndOfTurnKeptLine(string where, int completionTokens, int kept) =>
        "crucible_end_of_turn_kept " + Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["request_id"] = null,
            ["where"] = where,
            ["completion_tokens"] = completionTokens,
            ["kept"] = kept,
        });

    private static string Json(Dictionary<string, object?> fields) => JsonSerializer.Serialize(fields);
}