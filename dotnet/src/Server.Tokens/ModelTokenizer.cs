using System.Text.Json;
using Server.Model;
using Server.Templates.Jinja;
using Server.Thinking;

namespace Server.Tokens;

// Renders the checkpoint's chat template and encodes prompts to token IDs - the core of
// server/tokenization.py ModelTokenizer. The Rust tokenizer already matches added-token strings as
// single IDs, so encoding the rendered text gives the template's control tokens their IDs and the
// text between them their text IDs, exactly as one HF encode(add_special_tokens=false).
//
// Deferred (later milestones): RA-8 (special-token strings inside client content encoded as text),
// vision pad expansion, cache/shared-prefix token math, and the replay helpers.
public sealed class ModelTokenizer : IDisposable
{
    private readonly QwenTokenizer _tokenizer;
    private readonly JinTemplate _template;
    private IReadOnlyList<int>? _thinkCloseIds;

    public QwenTokenizer Tokenizer => _tokenizer;

    // Only this token ends the reasoning (ThinkSplitter): a quoted end tag in plain pieces stays reasoning.
    public int ThinkEndId => _tokenizer.ThinkEndId;

    // The end-of-turn token's string as plain-character ids (the end-of-turn guard writes it as text).
    public int[] EndOfTurnTextIds(int tokenId) => _tokenizer.EndOfTurnTextIds(tokenId);

    public ModelTokenizer(string tokenizerJsonPath, string chatTemplatePath)
    {
        _tokenizer = new QwenTokenizer(tokenizerJsonPath);
        _template = new JinTemplate(File.ReadAllText(chatTemplatePath));
    }

    // The rendered chat prompt. The server always passes enable_thinking and reasoning_effort as
    // concrete values (never undefined); preserve_thinking is passed only when the request set it.
    // The tools come from the request (server/template.py ChatTemplate.render): none when the choice forbids
    // them, and a required or named choice adds its system instruction ahead of the messages.
    public string RenderChat(Request request, bool addGenerationPrompt = true)
    {
        var context = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["messages"] = PrepareMessages(ToJinList(request.Messages), request.ToolChoice),
            ["tools"] = request.ToolChoice is "none" ? new JinList() : ToJinList(request.Tools),
            ["add_generation_prompt"] = addGenerationPrompt,
            ["enable_thinking"] = request.EnableThinking,
            ["reasoning_effort"] = request.ReasoningEffort,
        };
        if (request.PreserveThinking is { } preserve) context["preserve_thinking"] = preserve;

        try
        {
            return _template.Render(context);
        }
        catch (JinTemplateException ex)
        {
            throw new ApiError(ex.Message, "messages");
        }
    }

    public int[] EncodePrompt(string text) => EncodeSafe(text, "prompt");

    // The forced close of a think block (ThinkBudget.CloseIds), tokenized once: the budget sentence, the
    // end tag as its own token, then the trailing newlines. It counts against max_tokens.
    public IReadOnlyList<int> ThinkCloseIds() =>
        _thinkCloseIds ??= ThinkBudget.CloseIds(t => _tokenizer.Encode(t), _tokenizer.ThinkEndId);

    // The reasoning and forced close as the next turn renders them: the template trims reasoning_content
    // and writes "\n</think>\n\n" after it, so a continuation can prefill that form instead of the generated
    // IDs and the replay tail matches it. `ids` are the generated IDs so far; RA-8 will keep added-token
    // strings inside the reasoning at their IDs from them (tokenization.py closed_think_ids).
    public IReadOnlyList<int> ClosedThinkIds(string reasoning, IReadOnlyList<int> ids)
    {
        var body = _tokenizer.Encode(reasoning.Trim() + "\n");
        return [.. body, ThinkEndId, .. _tokenizer.Encode("\n\n")];
    }

    // The prompt token IDs for a request: a completion token-ID prompt passes through; completion
    // text and chat prompts are encoded (chat renders the template first).
    public int[] Encode(Request request)
    {
        if (request.Kind != "chat")
        {
            if (request.PromptIds is { } ids) return ids;
            return EncodeSafe(request.PromptText!, "prompt");
        }
        return EncodeSafe(RenderChat(request), "messages");
    }

    private int[] EncodeSafe(string text, string param)
    {
        try
        {
            return _tokenizer.Encode(text);
        }
        catch (Exception ex)
        {
            throw new ApiError($"The prompt could not be tokenized. ({ex.GetType().Name})", param);
        }
    }

    // The system instruction a required or named tool choice adds, ahead of the client's messages.
    private static string? ToolChoiceInstruction(object? choice)
    {
        if (choice is "required") return "Call one of the available tools. Do not give a text-only answer.";
        if (choice is Dictionary<string, object?> dict && dict.GetValueOrDefault("function") is Dictionary<string, object?> fn &&
            fn.GetValueOrDefault("name") is string name)
            return "Call the function " + name + ". Do not call another function.";
        return null;
    }

    // A required or named choice extends the leading system message, or adds one when there is none.
    private static JinList PrepareMessages(JinList messages, object? toolChoice)
    {
        var instruction = ToolChoiceInstruction(toolChoice);
        if (instruction is null) return messages;
        if (messages.Items.Count > 0 && messages.Items[0] is JinDict first &&
            first.TryGet("role", out var role) && Equals(role, "system"))
        {
            if (!first.TryGet("content", out var content) || content is not string text)
                throw new ApiError("A system message must have text content.", "messages");
            first.Set("content", text + "\n\n" + instruction);
            return messages;
        }
        var system = new JinDict();
        system.Set("role", "system");
        system.Set("content", instruction);
        messages.Items.Insert(0, system);
        return messages;
    }

    // The object? convention of Server.Model to the Jinja value model: tojson reads JinDict and JinList, and
    // their key order is the order the request wrote (the template renders each tool with |tojson).
    private static JinList ToJinList(IReadOnlyList<object?> values)
    {
        var list = new JinList();
        foreach (var value in values) list.Items.Add(ToJin(value));
        return list;
    }

    private static object? ToJin(object? value) => value switch
    {
        Dictionary<string, object?> dict => ToJinDict(dict),
        List<object?> list => ToJinList(list),
        _ => value,   // null, bool, long, double and string are Jinja values already
    };

    private static JinDict ToJinDict(Dictionary<string, object?> dict)
    {
        var jin = new JinDict();
        foreach (var (key, item) in dict) jin.Set(key, ToJin(item));
        return jin;
    }

    public void Dispose() => _tokenizer.Dispose();
}
