using Server.Thinking;
using Xunit;

namespace Server.Tests;

// Unit parity for the thinking split and budget policy: mirrors server/tests/test_thinking.py
// SplitterTest and server/tests/test_think_budget.py PolicyTest plus the skips_thinking boundaries
// from test_min_thinking.py.
public class ThinkingTests
{
    private const int EndId = 248069; // </think> in the Qwen vocab

    private static readonly string[] Thought =
        ["\nThe user", " wants 17+25", " = 42.\n</th", "ink>\n\n", "The sum", " is 42."];

    private static (string Reasoning, string Answer) RunPieces(IEnumerable<string> pieces, bool enabled = true)
    {
        var splitter = new ThinkSplitter(enabled);
        var reasoning = "";
        var answer = "";
        foreach (var piece in pieces)
        {
            var (r, a) = splitter.Feed(piece);
            reasoning += r;
            answer += a;
        }
        var (flushedR, flushedA) = splitter.Flush();
        return (reasoning + flushedR, answer + flushedA);
    }

    [Fact]
    public void Tag_Split_Across_Pieces()
    {
        Assert.Equal(("The user wants 17+25 = 42.\n", "The sum is 42."), RunPieces(Thought));
    }

    [Fact]
    public void Tag_One_Character_At_A_Time()
    {
        Assert.Equal(("abc", "xyz"), RunPieces("abc</think>\n\nxyz".Select(ch => ch.ToString())));
    }

    [Fact]
    public void Answer_Keeps_Leading_Indentation()
    {
        Assert.Equal(("x", "    code"), RunPieces(["x</think>\n\n", "    code"]));
    }

    [Fact]
    public void Unclosed_Thinking_Is_All_Reasoning()
    {
        Assert.Equal(("still thinking </th", ""), RunPieces(["still thinking </th"]));
    }

    [Fact]
    public void Disabled_Passes_Everything()
    {
        Assert.Equal(("", "\n\nHello </think> world"), RunPieces(["\n\nHello </think> world"], enabled: false));
    }

    [Fact]
    public void Only_The_End_Token_Closes_Reasoning()
    {
        var splitter = new ThinkSplitter(true, endId: EndId);
        Assert.Equal(("The user thinks.", ""), splitter.Feed("The user thinks.", 101));
        // A quoted end tag as plain pieces stays reasoning.
        Assert.Equal(("</think>", ""), splitter.Feed("</think>", 102));
        Assert.True(splitter.Thinking);
        Assert.Equal(("\n\nAnswer", ""), splitter.Feed("\n\nAnswer", 103));
        Assert.Equal(("", ""), splitter.Flush());
        Assert.Equal("The user thinks.</think>\n\nAnswer", splitter.Reasoning);
    }

    [Fact]
    public void End_Token_Closes_And_Answer_Follows()
    {
        var splitter = new ThinkSplitter(true, endId: EndId);
        Assert.Equal(("thinking ", ""), splitter.Feed("thinking ", 101));
        Assert.True(splitter.Thinking);
        Assert.Equal(("", ""), splitter.Feed("</think>", EndId));
        Assert.False(splitter.Thinking);
        Assert.Equal(("", "answer"), splitter.Feed("\n\nanswer", 102)); // leading newlines strip once
        Assert.Equal("thinking ", splitter.Reasoning);
        Assert.Equal("answer", splitter.Answer);
    }

    [Fact]
    public void End_Token_Text_Splits_At_Last_Tag()
    {
        var splitter = new ThinkSplitter(true, endId: EndId);
        Assert.Equal(("x", ""), splitter.Feed("x", 101));
        // Text before the tag inside the end token's own piece stays reasoning.
        Assert.Equal(("y", ""), splitter.Feed("y</think>", EndId));
        Assert.Equal("xy", splitter.Reasoning);
    }

    [Fact]
    public void End_Token_Without_Tag_In_Text_Closes_With_Reasoning()
    {
        var splitter = new ThinkSplitter(true, endId: EndId);
        Assert.Equal(("oops", ""), splitter.Feed("oops", EndId));
        Assert.False(splitter.Thinking);
        Assert.Equal(("", "rest"), splitter.Feed("rest", 102));
    }

    [Fact]
    public void Room_Is_The_Reference_Rule()
    {
        Assert.Equal(4915, ThinkBudget.AnswerRoom(32768));
        Assert.Equal(1024, ThinkBudget.AnswerRoom(2048));
        Assert.Equal(100, ThinkBudget.AnswerRoom(2048, 100));
        Assert.Equal(0, ThinkBudget.AnswerRoom(2048, 0));
    }

    [Fact]
    public void Cap_Policy()
    {
        Assert.Equal(new ThinkCap(27853, "answer_room"), ThinkBudget.Cap(32768));
        Assert.Equal(new ThinkCap(1024, "answer_room"), ThinkBudget.Cap(2048));
        Assert.Equal(new ThinkCap(1, "answer_room"), ThinkBudget.Cap(256));
        Assert.Equal(new ThinkCap(500, "max_thinking_tokens"), ThinkBudget.Cap(32768, budget: 500));
        Assert.Equal(new ThinkCap(27853, "answer_room"), ThinkBudget.Cap(32768, budget: 30000));
        Assert.Null(ThinkBudget.Cap(32768, roomSetting: 0));
        Assert.Equal(new ThinkCap(700, "max_thinking_tokens"), ThinkBudget.Cap(32768, budget: 700, roomSetting: 0));
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(1100, true)]
    [InlineData(1279, true)]  // limit 255
    [InlineData(1280, false)] // limit 256
    public void Skips_Thinking_Limit_Boundaries(int maxTokens, bool expected) =>
        Assert.Equal(expected, ThinkBudget.SkipsThinking(maxTokens, minimum: 256));

    [Fact]
    public void Skips_Thinking_Off_Rules()
    {
        Assert.True(ThinkBudget.SkipsThinking(10, roomSetting: 5, minimum: 256)); // an explicit room of 5 leaves 5
        Assert.False(ThinkBudget.SkipsThinking(256, minimum: 0));                 // the rule is off
        Assert.False(ThinkBudget.SkipsThinking(256, budget: 50, minimum: 256));   // an explicit thinking budget
        Assert.False(ThinkBudget.SkipsThinking(256, roomSetting: 0, minimum: 256)); // the room is 0
    }

    [Fact]
    public void Close_Ids_Wrap_The_Budget_Sentence()
    {
        var table = new Dictionary<string, int[]>
        {
            ["\n\n" + ThinkBudget.QwenBudgetSentence + "\n"] = [1, 2, 3],
            ["\n\n"] = [4, 5],
        };
        Assert.Equal([1, 2, 3, EndId, 4, 5], ThinkBudget.CloseIds(t => table[t], EndId));
        // The Hy4-flash template writes the answer directly after its end tag: no newline before or after.
        var hy4 = new Dictionary<string, int[]> { ["\n\n" + ThinkBudget.QwenBudgetSentence] = [7] };
        Assert.Equal([7, EndId], ThinkBudget.CloseIds(t => hy4[t], EndId, before: "", after: ""));
    }
}