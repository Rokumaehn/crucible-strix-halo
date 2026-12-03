namespace Server.Engine;

// Protocol constants mirroring server/backend.py and server/api.py.
public static class EngineConstants
{
    // Line limit of an engine that does not report one (an older engine).
    public const int EngineLineBytes = 2 * 1024 * 1024;
    // The accepted range for a reported line limit.
    public const int LineBytesLow = 1024;
    public const int LineBytesHigh = 1 << 30;
    // The reader rejects an engine event longer than this.
    public const int MaxEventBytes = 65536;
    // Room for the batch/stage op wrapper and the newline.
    public const int LineWrapperBytes = 128;
    // RA-6: how long the serial worker waits for a full client queue before stopping that output.
    public static readonly TimeSpan OutputTimeout = TimeSpan.FromSeconds(30);
    // Qwen stop ids (im_end, endoftext).
    public static readonly int[] StopIds = [248046, 248044];
}

public sealed record ModelInfo(string Arch, int Vocab, int Eos, int Layers, int Hidden)
{
    public static readonly ModelInfo Legacy = new("qwen4_exp", 248320, 248044, 48, 2560);
}
