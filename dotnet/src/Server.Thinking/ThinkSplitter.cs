namespace Server.Thinking;

// Split generated thinking text from the answer when a chat request enables thinking (server/thinking.py).
// With thinking on, the chat template ends the prompt with "<think>\n", so the model writes its reasoning
// first and closes it with "</think>". Clients expect that text in reasoning_content and send it back as
// assistant reasoning_content, which the template renders inside <think> again. With thinking off the
// splitter passes every character through unchanged.
public sealed class ThinkSplitter
{
    public const string End = "</think>";

    private readonly string _end;
    private readonly int? _endId;
    private string _pending = "";
    private bool _started;
    private bool _answerStarted;

    public ThinkSplitter(bool enabled, string end = End, int? endId = null)
    {
        Enabled = enabled;
        _end = end;
        _endId = endId;
        Thinking = enabled;
    }

    public bool Enabled { get; }

    // True while the reasoning block is still open. The driver captures this BEFORE Feed to know whether
    // the token just decoded belongs to reasoning (the end-tag token counts too).
    public bool Thinking { get; private set; }

    // Everything classified so far: the reasoning text and the answer text after the end tag, as returned.
    public string Reasoning { get; private set; } = "";
    public string Answer { get; private set; } = "";

    // Text held back at the end (a suffix that could start the end tag). response.py calls_from_reasoning
    // reads reasoning + pending while the block is open.
    public string Pending => _pending;

    // Return (reasoning delta, answer delta) for one piece of decoded text - the text of `token` if one is
    // given. With an end id, only that token ends the reasoning, as in the engine grammar and the forced
    // close: the same text as plain pieces (a quoted end tag) stays reasoning. With no id (a stub
    // tokenizer) the text ends it.
    public (string Reasoning, string Answer) Feed(string text, int? token = null)
    {
        if (!Thinking) return ("", AppendAnswer(text));
        var combined = _pending + text;
        if (_endId is int endId)
        {
            if (token != endId)
            {
                _pending = "";
                return (Reason(combined), "");
            }
            // The end token's text can follow the held bytes of earlier tokens: split at its last tag.
            Thinking = false;
            _pending = "";
            var end = combined.LastIndexOf(_end, StringComparison.Ordinal);
            if (end < 0) return (Reason(combined), "");
            return (Reason(combined[..end]), AppendAnswer(combined[(end + _end.Length)..]));
        }
        var found = combined.IndexOf(_end, StringComparison.Ordinal);
        if (found >= 0)
        {
            Thinking = false;
            _pending = "";
            return (Reason(combined[..found]), AppendAnswer(combined[(found + _end.Length)..]));
        }
        // Hold back a suffix that could start the end tag in the next piece.
        var keep = 0;
        for (var length = Math.Min(combined.Length, _end.Length - 1); length > 0; length--)
        {
            if (_end.StartsWith(combined[^length..], StringComparison.Ordinal)) { keep = length; break; }
        }
        _pending = keep > 0 ? combined[^keep..] : "";
        return (Reason(combined[..(combined.Length - keep)]), "");
    }

    // Text held at the end of generation: reasoning that never reached the end tag.
    public (string Reasoning, string Answer) Flush()
    {
        if (!Thinking) return ("", "");
        var text = _pending;
        _pending = "";
        return (Reason(text), "");
    }

    private string Reason(string text)
    {
        if (!_started)
        {
            text = text.TrimStart('\n');
            _started = text.Length > 0;
        }
        Reasoning += text;
        return text;
    }

    private string AppendAnswer(string text)
    {
        if (Enabled && !_answerStarted)
        {
            // The template writes "</think>\n\n" before the answer and trims it on replay. Strip newlines
            // only, so an answer that starts with indented code keeps its indentation.
            text = text.TrimStart('\n');
            _answerStarted = text.Length > 0;
        }
        Answer += text;
        return text;
    }
}