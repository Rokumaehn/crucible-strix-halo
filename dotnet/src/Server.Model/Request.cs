using System.Text.Json;

namespace Server.Model;

// What a request that omits a field gets (server/api.py ServerDefaults). The built-in values are the
// ones the server always used; serve flags replace them. A request field always wins. MaxTokensAll
// models the "max" default (a request with no count gets all the context room after its prompt).
public sealed record ServerDefaults(
    double Temperature = 0,
    int TopK = 0,
    double TopP = 1,
    double MinP = 0,
    int MaxTokens = 128,
    bool MaxTokensAll = false);

// The validated request (server/api.py Request), core happy-path subset: chat/completion, prompt or
// messages, the count, sampling, thinking prompt controls, streaming, stop, the engine knobs, and the
// OpenAI tool definitions/choice plus their conversation history. Structured output, logprobs, and vision
// are added in their own milestones. PromptIds borrows from the parsed request body: keep its JsonDocument
// alive for the request's lifetime.
public sealed record Request
{
    public required string Kind { get; init; }              // "chat" or "completion"
    public required string Model { get; init; }
    public required int MaxTokens { get; init; }
    public bool MaxTokensAll { get; init; }                 // no count and the default is "max"
    public int Spec { get; init; } = 7;
    public bool Stream { get; init; }
    public bool IncludeUsage { get; init; }

    public bool EnableThinking { get; init; }
    public string ReasoningEffort { get; init; } = "xhigh";
    public bool? PreserveThinking { get; init; }
    public string? EffortWord { get; init; }
    public int? ThinkingBudget { get; init; }
    // Server-set marker (never from a client): "min_thinking_tokens" when the plan served a thinking
    // request with thinking off because the close limit left no room. Reported as reasoning_skipped_by.
    public string? ThinkingSkippedBy { get; init; }

    public bool ReturnTokenIds { get; init; }

    public string? PromptText { get; init; }                // completion: text prompt
    public int[]? PromptIds { get; init; }                  // completion: token-ID prompt
    // Normalized history messages (each a convention dict {role, content, reasoning_content, ...}) exactly as
    // tool_requests.chat_messages returns them, so they no longer borrow from the parsed request body.
    public IReadOnlyList<object?> Messages { get; init; } = [];

    // Normalized tool definitions (each a convention dict {type:"function", function:{name,...,parameters}}),
    // the validated tool_choice (a string "auto"/"none"/"required" or {type:"function",function:{name}}), and
    // the parallel_tool_calls flag. Completion requests carry no tools: empty list, "auto", and true.
    public IReadOnlyList<object?> Tools { get; init; } = [];
    public object? ToolChoice { get; init; } = "auto";
    public bool ParallelToolCalls { get; init; } = true;

    public double Temperature { get; init; }
    public int TopK { get; init; }
    public double TopP { get; init; }
    public double MinP { get; init; }
    public ulong Seed { get; init; }
    public string CacheControl { get; init; } = "auto";
    public double DraftQ { get; init; } = 0.3;
    public string DraftHead { get; init; } = "64k";
    public int MtpPrefix { get; init; } = QwenIds.MtpWindow;
    public int? DraftAdapt { get; init; }
    public IReadOnlyList<string> Stop { get; init; } = [];
}
