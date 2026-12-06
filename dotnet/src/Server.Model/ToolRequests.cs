using System.Text;
using System.Text.RegularExpressions;

namespace Server.Model;

// Normalize OpenAI tool definitions, choices, and conversation history before the checkpoint template sees
// them (server/tool_requests.py). Values use the object? convention from JsonValue.cs.
public static class ToolRequests
{
    // Python NAME.fullmatch: the whole string is 1..64 letters, digits, underscores, or hyphens.
    private static readonly Regex NamePattern = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);

    // The message roles a history may hold, in the order the template expects them (tool_requests.ROLES).
    public static readonly string[] Roles = ["system", "user", "assistant", "tool"];

    public static string FunctionName(object? value, string field)
    {
        if (value is not string s || !NamePattern.IsMatch(s))
            throw new ApiError("Function names must use 1 to 64 letters, digits, underscores, or hyphens.", field);
        return s;
    }

    // Validate and normalize the tools list. One WorkBudget is shared across every tool, so the combined
    // schema work of all functions is bounded together (mirrors test_input_budget_is_shared_across_functions).
    public static IReadOnlyList<object?> ValidateTools(object? value)
    {
        if (value is not List<object?> list || list.Count > 128)
            throw new ApiError("tools must be a list of at most 128 functions.", "tools");
        var normalized = new List<object?>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var budget = new WorkBudget();
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> tool || !SubsetOf(tool, "type", "function") ||
                !tool.TryGetValue("type", out var tyVal) || tyVal is not string ty || ty != "function")
                throw new ApiError("Each tool must have type function and a function object.", "tools");
            if (!tool.TryGetValue("function", out var fnVal) || fnVal is not Dictionary<string, object?> fn ||
                !SubsetOf(fn, "name", "description", "parameters", "strict"))
                throw new ApiError("A function supports name, description, parameters, and strict only.", "tools");

            var name = FunctionName(fn.GetValueOrDefault("name"), "tools");
            if (!names.Add(name))
                throw new ApiError("Tool function names must be unique.", "tools");
            if (fn.ContainsKey("description") && fn["description"] is not string)
                throw new ApiError("A tool description must be text.", "tools");
            if (fn.ContainsKey("strict") && fn["strict"] is not bool)
                throw new ApiError("A tool strict flag must be true or false.", "tools");

            object? parameters = fn.TryGetValue("parameters", out var p)
                ? p
                : new Dictionary<string, object?> { ["type"] = "object", ["properties"] = new Dictionary<string, object?>() };
            if (parameters is not Dictionary<string, object?> ps)
                throw new ApiError("Function parameters must describe a JSON object.", "tools");
            var declared = ps.TryGetValue("type", out var dt) ? dt : "object";
            if (declared is not string dts || dts != "object")
                throw new ApiError("Function parameters must describe a JSON object.", "tools");
            var properties = ps.TryGetValue("properties", out var pr) ? pr : new Dictionary<string, object?>();
            if (properties is not Dictionary<string, object?> props)
                throw new ApiError("Function parameter properties must be an object.", "tools");
            foreach (var (key, schema) in props)
                if (key.Length == 0 || key.Length > 256 || key.IndexOfAny(['<', '>', '\r', '\n']) >= 0 ||
                    schema is not (Dictionary<string, object?> or bool))
                    throw new ApiError("Parameter names must fit a template tag; each schema must be an object or boolean.", "tools");

            try
            {
                budget.Inspect(parameters);
                // json_value raises ApiError (it propagates); inspect/check_schema raise ValueError (remapped below).
                var toolValue = JsonValue.Validate(new Dictionary<string, object?>
                {
                    ["type"] = "function",
                    ["function"] = WithParameters(fn, parameters),
                }, "tools");
                var toolFn = (Dictionary<string, object?>)((Dictionary<string, object?>)toolValue!)["function"]!;
                var toolParams = toolFn["parameters"];
                ToolSchema.CheckSchema(toolParams, toolParams, budget);
                normalized.Add(toolValue);
            }
            catch (ValueError)
            {
                throw new ApiError("The tool schema is invalid or exceeds its size, depth, reference, or work limit.", "tools");
            }
        }
        return normalized;
    }

    public static object? ValidateChoice(object? value, IReadOnlyList<object?> tools)
    {
        if (value is string s && s is "auto" or "none" or "required")
        {
            if (s == "required" && tools.Count == 0)
                throw new ApiError("tool_choice required needs at least one tool.", "tool_choice");
            return s;
        }
        if (value is Dictionary<string, object?> dict && SameKeySet(dict, "type", "function") &&
            dict["type"] is string dt && dt == "function" &&
            dict["function"] is Dictionary<string, object?> fn && SameKeySet(fn, "name"))
        {
            var name = FunctionName(fn["name"], "tool_choice");
            if (tools.Any(t => t is Dictionary<string, object?> td && td["function"] is Dictionary<string, object?> tf &&
                               tf["name"] is string tn && tn == name))
                return new Dictionary<string, object?> { ["type"] = "function", ["function"] = new Dictionary<string, object?> { ["name"] = name } };
        }
        throw new ApiError("tool_choice must be auto, none, required, or one advertised function.", "tool_choice");
    }

    // function | dict(parameters=parameters): the function's own keys with parameters forced to the validated value.
    private static Dictionary<string, object?> WithParameters(Dictionary<string, object?> fn, object? parameters)
    {
        var merged = new Dictionary<string, object?>(fn, StringComparer.Ordinal);
        merged["parameters"] = parameters;
        return merged;
    }

    // api.text_content: text as it is, or the joined text of a list of {type:"text", text:...} blocks. The port
    // has no image input, so any other part is refused here rather than by the vision check Python makes first.
    public static string TextContent(object? content)
    {
        if (content is string s) return s;
        if (content is List<object?> list)
        {
            var pieces = new StringBuilder();
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> part || !SubsetOf(part, "type", "text") ||
                    part.GetValueOrDefault("type") is not string ty || ty != "text" ||
                    part.GetValueOrDefault("text") is not string text)
                    throw new ApiError("Only text message content is supported. Images and video are not supported.", "messages");
                pieces.Append(text);
            }
            return pieces.ToString();
        }
        throw new ApiError("Message content must be text or a list of text blocks.", "messages");
    }

    // checked_history_calls: the assistant tool_calls of one history message, each normalized to
    // {id, type:"function", function:{name, arguments}}.
    private static IReadOnlyList<object?> CheckedHistoryCalls(object? value)
    {
        if (value is not List<object?> list || list.Count == 0 || list.Count > 128)
            throw new ApiError("Assistant tool_calls must be a nonempty list of at most 128 calls.", "messages");
        var result = new List<object?>();
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> call || !SameKeySet(call, "id", "type", "function") ||
                call["type"] is not string ty || ty != "function" || call["id"] is not string id ||
                id.Length is 0 or > 256)
                throw new ApiError("Each assistant tool call needs id, type function, and a function object.", "messages");
            if (call["function"] is not Dictionary<string, object?> fn || !SameKeySet(fn, "name", "arguments"))
                throw new ApiError("Each tool call function needs name and arguments.", "messages");
            result.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = JsonValue.Validate(id, "messages"),
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = FunctionName(fn["name"], "messages"),
                    ["arguments"] = JsonValue.HistoryArguments(fn["arguments"], "messages"),
                },
            });
        }
        return result;
    }

    // history_calls: the same, with every failure reported as invalid_tool_call_history.
    public static IReadOnlyList<object?> HistoryCalls(object? value)
    {
        try { return CheckedHistoryCalls(value); }
        catch (ApiError error)
        {
            throw new ApiError(error.Message, error.Param, error.Status, "invalid_tool_call_history");
        }
    }

    // normalize_message: one history message reduced to the fields the template reads, with its reasoning
    // aliases reconciled, its content joined to text, and its tool calls and result id validated.
    public static Dictionary<string, object?> NormalizeMessage(object? item, int index)
    {
        var where = $"messages[{index}]";
        if (item is not Dictionary<string, object?> msg)
            throw new ApiError($"{where} must be an object.", "messages");
        var role = msg.GetValueOrDefault("role") as string;
        // "reasoning" is the same history field as "reasoning_content" under the name other engines use.
        var allowed = new List<string> { "role", "content", "reasoning_content", "reasoning" };
        if (role == "assistant") allowed.Add("tool_calls");
        if (role == "tool") { allowed.Add("tool_call_id"); allowed.Add("name"); }
        var extra = msg.Keys.Where(key => !allowed.Contains(key)).OrderBy(key => key, StringComparer.Ordinal).ToList();
        if (extra.Count > 0)
        {
            var names = string.Join(", ", extra.Take(8).Select(name => name.Length > 64 ? name[..64] : name)) +
                        (extra.Count > 8 ? ", ..." : "");
            var label = Array.IndexOf(Roles, role) >= 0 ? $" ({role})" : "";
            throw new ApiError($"{where}{label} has unsupported fields: {names}. This role accepts: " +
                               $"{string.Join(", ", allowed.OrderBy(key => key, StringComparer.Ordinal))}.", "messages");
        }
        if (Array.IndexOf(Roles, role) < 0 || (role == "system" && index != 0))
            throw new ApiError($"{where}: use system first, then user, assistant, or tool messages.", "messages");

        // An empty string or null counts as absent (proxies send null for unset fields); two different texts are refused.
        var texts = new List<string>();
        foreach (var key in new[] { "reasoning_content", "reasoning" })
        {
            if (msg.GetValueOrDefault(key) is null) continue;
            if (msg[key] is not string s) throw new ApiError($"{where} {key} must be a string.", "messages");
            if (s.Length > 0) texts.Add(s);
        }
        if (texts.Distinct(StringComparer.Ordinal).Count() > 1)
            throw new ApiError($"{where} has reasoning and reasoning_content with different text. Send one of them, or the same text in both.", "messages");
        var reasoning = texts.Count > 0 ? texts[0] : "";

        var calls = msg.ContainsKey("tool_calls") ? HistoryCalls(msg["tool_calls"]) : null;
        var content = role == "assistant" && calls is { Count: > 0 } && msg.GetValueOrDefault("content") is null
            ? ""
            : TextContent(msg.GetValueOrDefault("content"));
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = role,
            ["content"] = JsonValue.Validate(content, "messages"),
            ["reasoning_content"] = JsonValue.Validate(reasoning, "messages"),
        };
        if (calls is { Count: > 0 }) result["tool_calls"] = calls;
        if (role == "tool")
        {
            if (msg.GetValueOrDefault("tool_call_id") is not string callId || callId.Length == 0)
                throw new ApiError($"{where} (tool) needs a tool_call_id.", "messages");
            result["tool_call_id"] = JsonValue.Validate(callId, "messages");
            if (msg.ContainsKey("name")) result["name"] = FunctionName(msg["name"], "messages");
        }
        return result;
    }

    // chat_messages: the whole history, with every tool result matched to the assistant call that asked for it,
    // every call id unique, and a user query present.
    public static IReadOnlyList<object?> ChatMessages(object? value)
    {
        if (value is not List<object?> list || list.Count == 0)
            throw new ApiError("messages must be a nonempty list.", "messages");
        var messages = new List<object?>();
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < list.Count; index++)
        {
            var message = NormalizeMessage(list[index], index);
            if ((string)message["role"]! == "tool")
            {
                var callId = (string)message["tool_call_id"]!;
                if (!pending.TryGetValue(callId, out var asked) ||
                    (message.ContainsKey("name") && (string)message["name"]! != asked))
                    throw new ApiError("A tool result must match one pending assistant tool call.", "messages");
                pending.Remove(callId);
            }
            else if (pending.Count > 0)
                throw new ApiError("Return all pending tool results before the next conversation message.", "messages");
            if (message.GetValueOrDefault("tool_calls") is List<object?> calls)
                foreach (var item in calls)
                {
                    // HistoryCalls built these, so the shapes below hold; the ! only satisfies the nullable analysis.
                    var call = (Dictionary<string, object?>)item!;
                    var function = (Dictionary<string, object?>)call["function"]!;
                    var id = (string)call["id"]!;
                    if (!seen.Add(id))
                        throw new ApiError("Tool call IDs must be unique in the conversation.", "messages");
                    pending[id] = (string)function["name"]!;
                }
            messages.Add(message);
        }
        if (pending.Count > 0)
            throw new ApiError("The conversation has tool calls without tool results.", "messages");
        if (!messages.Any(item => item is Dictionary<string, object?> d && Equals(d.GetValueOrDefault("role"), "user")))
            throw new ApiError("messages must contain a user query.", "messages");
        return messages;
    }


    private static bool SubsetOf(Dictionary<string, object?> dict, params string[] allowed) =>
        dict.Keys.All(k => Array.IndexOf(allowed, k) >= 0);

    private static bool SameKeySet(Dictionary<string, object?> dict, params string[] keys) =>
        dict.Count == keys.Length && dict.Keys.All(k => Array.IndexOf(keys, k) >= 0);
}