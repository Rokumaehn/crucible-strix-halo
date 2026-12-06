namespace Server.Thinking;

// Close a thinking block that runs too long, as Halogen 0.15 does, so a capped turn still ends with an
// answer (server/think_budget.py).
//
// Halogen's rule:
// - The answer room is max(1024, 15% of max_tokens) unless the operator sets a number (0 turns it off).
// - The think block closes after max(1, max_tokens - room) generated tokens, or after the request's own
//   thinking budget (max_thinking_tokens and its aliases) when that is smaller.
// - A request with no explicit budget whose limit above is below --min-thinking-tokens is served with
//   thinking off (skips_thinking), because a close that early writes the budget sentence as the whole
//   reasoning.
// - The close is "\n\n" + Qwen's budget sentence + "\n", then </think>, then "\n\n". It counts against
//   max_tokens.
// The count is on generated tokens, so the close lands on the same token with any decode mode or load.
public readonly record struct ThinkCap(int Tokens, string By);

public static class ThinkBudget
{
    public const string QwenBudgetSentence = "Considering the limited time by the user, I have to " +
        "give the solution based on the thinking directly now.";
    public const string ThinkEnd = "</think>";
    public const int RoomFloor = 1024;
    public const int RoomPercent = 15;

    // --min-thinking-tokens default. Below it the forced close sentence (about 25 tokens) is a large part
    // of the thinking, and real thinking has no room.
    public const int MinThinkingDefault = 256;
    public const string SkippedBy = "min_thinking_tokens";

    // Tokens of max_tokens kept for the answer. null selects Halogen's policy; 0 is off.
    public static int AnswerRoom(int maxTokens, int? setting = null) =>
        setting ?? Math.Max(RoomFloor, maxTokens * RoomPercent / 100);

    // The generated-token count at which the server closes the think block, or null.
    public static ThinkCap? Cap(int maxTokens, int? budget = null, int? roomSetting = null)
    {
        ThinkCap? cap = budget is int b && b != 0 ? new ThinkCap(b, "max_thinking_tokens") : null;
        var room = AnswerRoom(maxTokens, roomSetting);
        if (room > 0)
        {
            var limit = Math.Max(1, maxTokens - room);
            if (cap is null || cap.Value.Tokens > limit) cap = new ThinkCap(limit, "answer_room");
        }
        return cap;
    }

    // True when the request is served with thinking off: no explicit thinking budget, and the answer room
    // leaves fewer than `minimum` tokens (max_tokens - room, before Cap's max(1, ...)) before the close.
    // An explicit budget (the request's or --max-thinking-tokens) is the user's intent, so it never skips.
    // Room 0 never closes the block, so it never skips. minimum 0 is the rule off.
    public static bool SkipsThinking(int maxTokens, int? budget = null, int? roomSetting = null, int minimum = 0)
    {
        if (minimum <= 0 || budget is int b && b != 0) return false;
        var room = AnswerRoom(maxTokens, roomSetting);
        return room > 0 && maxTokens - room < minimum;
    }

    // Token IDs of the forced close. The end tag is its own token, as the template writes it. `encode`
    // maps text to ids without special tokens (the tokenizer's encode(add_special_tokens=false)).
    public static IReadOnlyList<int> CloseIds(Func<string, int[]> encode, int endId,
        string before = "\n", string after = "\n\n")
    {
        var ids = new List<int>(encode("\n\n" + QwenBudgetSentence + before));
        ids.Add(endId);
        if (after.Length > 0) ids.AddRange(encode(after));
        return ids;
    }
}