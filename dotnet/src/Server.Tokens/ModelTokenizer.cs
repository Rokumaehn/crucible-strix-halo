using System.Text.Json;
using Server.Model;
using Server.Templates.Jinja;

namespace Server.Tokens;

// Renders the checkpoint's chat template and encodes prompts to token IDs - the core of
// server/tokenization.py ModelTokenizer. The Rust tokenizer already matches added-token strings as
// single IDs, so encoding the rendered text gives the template's control tokens their IDs and the
// text between them their text IDs, exactly as one HF encode(add_special_tokens=false).
//
// Deferred (later milestones): RA-8 (special-token strings inside client content encoded as text),
// vision pad expansion, cache/shared-prefix token math, and the think-close/replay helpers.
public sealed class ModelTokenizer : IDisposable
{
    private readonly QwenTokenizer _tokenizer;
    private readonly JinTemplate _template;

    public QwenTokenizer Tokenizer => _tokenizer;

    public ModelTokenizer(string tokenizerJsonPath, string chatTemplatePath)
    {
        _tokenizer = new QwenTokenizer(tokenizerJsonPath);
        _template = new JinTemplate(File.ReadAllText(chatTemplatePath));
    }

    // The rendered chat prompt. The server always passes enable_thinking and reasoning_effort as
    // concrete values (never undefined); preserve_thinking is passed only when the request set it.
    public string RenderChat(Request request, bool addGenerationPrompt = true)
    {
        var context = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["messages"] = MessagesToJin(request.Messages),
            ["tools"] = new JinList(),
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

    private static JinList MessagesToJin(IReadOnlyList<JsonElement> messages)
    {
        var list = new JinList();
        foreach (var message in messages) list.Items.Add(JinJson.FromJson(message));
        return list;
    }

    public void Dispose() => _tokenizer.Dispose();
}
