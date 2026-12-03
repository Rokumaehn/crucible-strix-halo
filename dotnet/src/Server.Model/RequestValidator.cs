using System.Security.Cryptography;
using System.Text.Json;

namespace Server.Model;

// Validate the supported OpenAI request subset before queueing GPU work. A faithful port of the core
// of server/api.py validate_request: unknown-field rejection, range checks, the thinking prompt
// controls, stop, and messages/prompt. Tools, structured output, logprobs, and vision are rejected as
// not supported until their milestones add them.
public static class RequestValidator
{
    // EFFORTS, in api.py's key order (the later key wins when two agree).
    private static readonly string[] EffortKeys = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    private static readonly Dictionary<string, string?> Efforts = new(StringComparer.Ordinal)
    {
        ["none"] = null, ["minimal"] = "low", ["low"] = "low", ["medium"] = "medium",
        ["high"] = "xhigh", ["xhigh"] = "xhigh", ["max"] = "xhigh",
    };
    private static readonly HashSet<string> TemplateKwargs =
        new(StringComparer.Ordinal) { "enable_thinking", "preserve_thinking", "reasoning_effort" };
    private static readonly string[] BudgetFields =
        ["max_thinking_tokens", "thinking_budget_tokens", "thinking_budget", "thinking_token_budget"];

    // The accepted top-level fields for the core subset. tools/tool_choice/parallel_tool_calls/
    // response_format/logprobs/top_logprobs are intentionally absent (rejected as unsupported).
    private static readonly HashSet<string> RequestFields = new(StringComparer.Ordinal)
    {
        "model", "messages", "prompt", "max_tokens", "max_completion_tokens", "temperature", "n",
        "stream", "stream_options", "spec", "enable_thinking", "reasoning_effort", "chat_template_kwargs",
        "max_thinking_tokens", "thinking_budget_tokens", "thinking_budget", "thinking_token_budget",
        "return_token_ids", "top_k", "top_p", "min_p", "seed", "draft_q", "draft_head",
        "mtp_prefix", "draft_adapt", "cache_control", "stop", "crucible_metrics",
    };

    public static Request ValidateChat(JsonElement body, string model, ServerDefaults? defaults = null, int vocab = QwenIds.Vocab)
        => Validate(body, "chat", model, defaults ?? new ServerDefaults(), vocab);

    public static Request ValidateCompletion(JsonElement body, string model, ServerDefaults? defaults = null, int vocab = QwenIds.Vocab)
        => Validate(body, "completion", model, defaults ?? new ServerDefaults(), vocab);

    private static Request Validate(JsonElement body, string kind, string model, ServerDefaults defaults, int vocab)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new ApiError("The request must be a JSON object.");
        RejectUnknown(body);

        var requested = Prop(body, "model") is { } m && m.ValueKind == JsonValueKind.String
            ? m.GetString()! : model;
        if (requested != model)
            throw new ApiError($"The loaded model is {model}.", "model", 404);

        Integer(body, "n", 1, 1, 1);
        var temperature = Number(body, "temperature", 0, 2, defaults.Temperature);
        var topK = (int)Integer(body, "top_k", 0, vocab, Math.Min(defaults.TopK, vocab));
        var topP = Number(body, "top_p", 0, 1, defaults.TopP);
        var minP = Number(body, "min_p", 0, 1, defaults.MinP);
        var seed = Seed(body);

        var cacheControl = String(body, "cache_control", "auto");
        if (cacheControl is not ("auto" or "bypass" or "refresh"))
            throw new ApiError("cache_control must be auto, bypass, or refresh.", "cache_control");

        var spec = (int)Integer(body, "spec", 0, 7, 7);
        var draftQ = Number(body, "draft_q", 0, 1, 0.3);
        var draftHead = String(body, "draft_head", "64k");
        if (draftHead is not ("full" or "64k"))
            throw new ApiError("draft_head must be full or 64k.", "draft_head");
        var mtpPrefix = (int)Integer(body, "mtp_prefix", 0, QwenIds.MaxMtpWindow, QwenIds.MtpWindow);
        int? draftAdapt = Has(body, "draft_adapt") ? (int)Integer(body, "draft_adapt", 0, 1, 0) : null;
        if (draftAdapt == 1 && draftHead != "64k")
            throw new ApiError("draft_adapt 1 requires the 64k head.", "draft_adapt");

        var (count, maxAll) = Count(body, defaults);
        var stream = Boolean(body, "stream", false);
        var includeUsage = StreamUsage(body);
        var (thinking, effort, preserve, effortWord) = ThinkingControls(body, false);
        var budget = ThinkingBudget(body);
        var tokenIds = Boolean(body, "return_token_ids", false);
        var stop = StopSequences.Validate(Prop(body, "stop"));

        string? promptText = null;
        int[]? promptIds = null;
        IReadOnlyList<JsonElement> messages = [];
        if (kind == "chat")
        {
            if (Has(body, "prompt"))
                throw new ApiError("Use messages for chat requests.", "prompt");
            messages = ValidateMessages(Prop(body, "messages"));
        }
        else
        {
            foreach (var field in new[] { "tools", "tool_choice", "parallel_tool_calls" })
                if (Has(body, field))
                    throw new ApiError("Tool fields are supported by chat completions only.", field);
            if (Has(body, "messages"))
                throw new ApiError("Use prompt for completion requests.", "messages");
            (promptText, promptIds) = ValidatePrompt(Prop(body, "prompt"), vocab);
        }

        return new Request
        {
            Kind = kind,
            Model = requested,
            MaxTokens = count,
            MaxTokensAll = maxAll,
            Spec = spec,
            Stream = stream,
            IncludeUsage = includeUsage,
            EnableThinking = thinking,
            ReasoningEffort = effort,
            PreserveThinking = preserve,
            EffortWord = effortWord,
            ThinkingBudget = budget,
            ReturnTokenIds = tokenIds,
            PromptText = promptText,
            PromptIds = promptIds,
            Messages = messages,
            Temperature = temperature,
            TopK = topK,
            TopP = topP,
            MinP = minP,
            Seed = seed,
            CacheControl = cacheControl,
            DraftQ = draftQ,
            DraftHead = draftHead,
            MtpPrefix = mtpPrefix,
            DraftAdapt = draftAdapt,
            Stop = stop,
        };
    }

    private static void RejectUnknown(JsonElement body)
    {
        string? first = null;
        foreach (var property in body.EnumerateObject())
            if (!RequestFields.Contains(property.Name) && (first is null || string.CompareOrdinal(property.Name, first) < 0))
                first = property.Name;
        if (first is not null)
            throw new ApiError($"{first} is not supported. Use temperature, top_k, top_p, min_p, and seed for sampling.", first);
    }

    private static (int count, bool maxAll) Count(JsonElement body, ServerDefaults defaults)
    {
        if (Has(body, "max_tokens") && Has(body, "max_completion_tokens"))
            throw new ApiError("Use max_tokens or max_completion_tokens, not both.", "max_tokens");
        var field = Has(body, "max_completion_tokens") ? "max_completion_tokens" : "max_tokens";
        var fill = !Has(body, field) && defaults.MaxTokensAll;
        if (fill) return (QwenIds.MaxCount, true);
        return ((int)Integer(body, field, 1, QwenIds.MaxCount, defaults.MaxTokens), false);
    }

    private static bool StreamUsage(JsonElement body)
    {
        var options = Prop(body, "stream_options");
        if (options is null) return false;
        if (options.Value.ValueKind != JsonValueKind.Object)
            throw new ApiError("stream_options supports include_usage only.", "stream_options");
        foreach (var property in options.Value.EnumerateObject())
            if (property.Name != "include_usage")
                throw new ApiError("stream_options supports include_usage only.", "stream_options");
        return Boolean(options.Value, "include_usage", false);
    }

    private static (bool thinking, string effort, bool? preserve, string? word) ThinkingControls(JsonElement body, bool defaultThinking)
    {
        var kwargs = Prop(body, "chat_template_kwargs");
        if (kwargs is not null && kwargs.Value.ValueKind != JsonValueKind.Object)
            throw new ApiError("chat_template_kwargs supports enable_thinking, preserve_thinking, and reasoning_effort only.", "chat_template_kwargs");
        if (kwargs is { } k && k.ValueKind == JsonValueKind.Object)
            foreach (var property in k.EnumerateObject())
                if (!TemplateKwargs.Contains(property.Name))
                    throw new ApiError("chat_template_kwargs supports enable_thinking, preserve_thinking, and reasoning_effort only.", "chat_template_kwargs");

        var sources = kwargs is { ValueKind: JsonValueKind.Object } kw ? new[] { body, kw } : new[] { body };

        var switches = new List<bool>();
        foreach (var source in sources)
            if (Has(source, "enable_thinking")) switches.Add(BooleanStrict(source, "enable_thinking"));
        if (switches.Distinct().Count() > 1)
            throw new ApiError("enable_thinking and chat_template_kwargs.enable_thinking disagree.", "enable_thinking");

        var efforts = new List<string>();
        foreach (var source in sources)
        {
            var e = Prop(source, "reasoning_effort");
            if (e is null || e.Value.ValueKind == JsonValueKind.Null) continue;
            if (e.Value.ValueKind != JsonValueKind.String || e.Value.GetString() is not { } word || !Efforts.ContainsKey(word))
                throw new ApiError("reasoning_effort must be none, minimal, low, medium, high, xhigh, or max.", "reasoning_effort");
            efforts.Add(word);
        }
        var levels = efforts.Select(x => Efforts[x]).Distinct().ToList();
        if (levels.Count > 1)
            throw new ApiError("reasoning_effort and chat_template_kwargs.reasoning_effort disagree.", "reasoning_effort");
        var level = levels.Count > 0 ? levels[0] : "xhigh";

        var thinking = switches.Count > 0 ? switches[0] : efforts.Count > 0 ? level is not null : defaultThinking;
        bool? preserve = kwargs is { ValueKind: JsonValueKind.Object } kk && Has(kk, "preserve_thinking")
            ? BooleanStrict(kk, "preserve_thinking") : null;
        var effortWord = efforts.Count > 0 ? efforts.MaxBy(x => Array.IndexOf(EffortKeys, x)) : null;
        return (thinking, level ?? "xhigh", preserve, effortWord);
    }

    private static int? ThinkingBudget(JsonElement body)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var name in BudgetFields)
        {
            var e = Prop(body, name);
            if (e is null || e.Value.ValueKind == JsonValueKind.Null) continue;
            values[name] = Integer(body, name, 1, QwenIds.MaxCount, 1);
        }
        if (values.Count == 0) return null;
        if (values.Values.Distinct().Count() > 1)
        {
            var keys = values.Keys.OrderBy(x => x, StringComparer.Ordinal).First();
            throw new ApiError("The thinking budget fields disagree.", keys);
        }
        return (int)values.Values.First();
    }

    private static IReadOnlyList<JsonElement> ValidateMessages(JsonElement? value)
    {
        if (value is null || value.Value.ValueKind != JsonValueKind.Array) return [];
        var messages = new List<JsonElement>();
        foreach (var message in value.Value.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object)
                throw new ApiError("Each message must be an object.", "messages");
            if (!message.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String)
                throw new ApiError("Each message needs a string role.", "messages");
            if (message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
                ValidateContent(content);
            messages.Add(message);
        }
        return messages;
    }

    private static void ValidateContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return;
        if (content.ValueKind != JsonValueKind.Array)
            throw new ApiError("Message content must be text or a list of text blocks.", "messages");
        foreach (var item in content.EnumerateArray())
        {
            var ok = item.ValueKind == JsonValueKind.Object
                     && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "text"
                     && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String;
            if (!ok)
                throw new ApiError("Only text message content is supported. Images and video are not supported.", "messages");
        }
    }

    private static (string? text, int[]? ids) ValidatePrompt(JsonElement? value, int vocab)
    {
        if (value is null) throw new ApiError("prompt must be nonempty text or one token-ID list. Batches are not supported.", "prompt");
        var prompt = value.Value;
        if (prompt.ValueKind == JsonValueKind.Array)
        {
            if (prompt.GetArrayLength() == 0)
                throw new ApiError("prompt must be nonempty text or one token-ID list. Batches are not supported.", "prompt");
            var ids = new List<int>();
            foreach (var item in prompt.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var id) || id < 0 || id >= vocab)
                    throw new ApiError($"prompt must be an integer in [0,{vocab - 1}].", "prompt");
                ids.Add(id);
            }
            return (null, ids.ToArray());
        }
        if (prompt.ValueKind == JsonValueKind.String && prompt.GetString() is { Length: > 0 } text)
            return (text, null);
        throw new ApiError("prompt must be nonempty text or one token-ID list. Batches are not supported.", "prompt");
    }

    // ---- scalar helpers (mirror api.py integer/number/boolean) ----

    private static JsonElement? Prop(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) ? value : null;

    private static bool Has(JsonElement body, string name) => body.TryGetProperty(name, out _);

    private static long Integer(JsonElement body, string name, long low, long high, long def)
    {
        var e = Prop(body, name);
        if (e is null) return def;
        if (e.Value.ValueKind != JsonValueKind.Number || !e.Value.TryGetInt64(out var value) || value < low || value > high)
            throw new ApiError($"{name} must be an integer in [{low},{high}].", name);
        return value;
    }

    private static double Number(JsonElement body, string name, double low, double high, double def)
    {
        var e = Prop(body, name);
        if (e is null) return def;
        if (e.Value.ValueKind != JsonValueKind.Number)
            throw new ApiError($"{name} must be a finite number in [{low},{high}].", name);
        var value = e.Value.GetDouble();
        if (double.IsNaN(value) || double.IsInfinity(value) || value < low || value > high)
            throw new ApiError($"{name} must be a finite number in [{low},{high}].", name);
        return value;
    }

    private static bool Boolean(JsonElement body, string name, bool def)
    {
        var e = Prop(body, name);
        if (e is null) return def;
        return ReadBool(e.Value, name);
    }

    private static bool BooleanStrict(JsonElement body, string name) => ReadBool(Prop(body, name)!.Value, name);

    private static bool ReadBool(JsonElement value, string name)
    {
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiError($"{name} must be true or false.", name);
        return value.GetBoolean();
    }

    private static string String(JsonElement body, string name, string def)
    {
        var e = Prop(body, name);
        if (e is null || e.Value.ValueKind != JsonValueKind.String) return def;
        return e.Value.GetString()!;
    }

    private static ulong Seed(JsonElement body)
    {
        var e = Prop(body, "seed");
        if (e is null) return (ulong)(uint)RandomNumberGenerator.GetInt32(0, int.MaxValue) | ((ulong)(uint)RandomNumberGenerator.GetInt32(0, int.MaxValue) << 32);
        if (e.Value.ValueKind != JsonValueKind.Number || !e.Value.TryGetUInt64(out var value))
            throw new ApiError("seed must be an integer in [0,18446744073709551615].", "seed");
        return value;
    }
}
