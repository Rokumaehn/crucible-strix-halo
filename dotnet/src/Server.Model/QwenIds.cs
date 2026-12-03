namespace Server.Model;

// Qwen special token IDs and the request-limit constants, mirroring server/api.py and the
// tokenizer's asserted special-ID table. The engine's ready event may override Vocab/Eos; these are
// the built-in Qwen values used for validation and offline tools.
public static class QwenIds
{
    public const int EndOfText = 248044; // endoftext
    public const int ImStart = 248045;   // im_start
    public const int ImEnd = 248046;     // im_end
    public const int ToolCall = 248058;  // tool_call open
    public const int ToolCallEnd = 248059; // tool_call close
    public const int ThinkStart = 248068; // think open
    public const int ThinkEnd = 248069;   // think close

    // End-of-turn IDs that end a reply and are never output text (api.py STOP_IDS).
    public static readonly int[] StopIds = [ImEnd, EndOfText];

    public const int Vocab = 248320;

    public const int MaxCount = 262144;      // max_tokens / max_completion_tokens upper bound
    public const int MtpWindow = 256;        // default mtp_prefix (serve --mtp-window)
    public const int MaxMtpWindow = 262144;  // mtp_prefix upper bound
}
