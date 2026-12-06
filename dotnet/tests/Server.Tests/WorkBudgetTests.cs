using Server.Model;
using Xunit;

namespace Server.Tests;

// Tests for the schema work budget (server/schema_limits.py): bounded work/depth, reference-identity memo
// caches, cycle refusal, and the inspect() node/reference/text limits the tool-schema engine relies on.
public class WorkBudgetTests
{
    [Fact]
    public void Visit_Enforces_Work_And_Depth_Limits()
    {
        var budget = new WorkBudget();
        budget.Visit(0);
        Assert.Throws<ValueError>(() => budget.Visit(65)); // depth > 64

        var exhausted = new WorkBudget();
        for (var i = 0; i < WorkBudget.MaxWork; i++) exhausted.Visit(0); // remaining hits exactly 0
        Assert.Throws<ValueError>(() => exhausted.Visit(0));             // one more goes negative
    }

    [Fact]
    public void Memo_Caches_By_Reference_Identity()
    {
        var budget = new WorkBudget();
        var root = new Dictionary<string, object?>();
        var schema = new Dictionary<string, object?> { ["type"] = "string" };
        var calls = 0;
        HashSet<string> Compute() { calls++; return new HashSet<string> { "string" }; }

        var key = new MemoKey(root, schema);
        var first = budget.Memo("types", key, 0, Compute);
        var second = budget.Memo("types", key, 0, Compute);
        Assert.Equal(1, calls);          // served from cache
        Assert.Same(first, second);      // same instance returned

        var equalButDistinct = new Dictionary<string, object?> { ["type"] = "string" };
        var third = budget.Memo("types", new MemoKey(root, equalButDistinct), 0, Compute);
        Assert.Equal(2, calls);          // distinct reference recomputes (mirrors Python id())
        Assert.NotSame(first, third);
    }

    [Fact]
    public void Memo_Detects_Cyclic_Keys()
    {
        var budget = new WorkBudget();
        var root = new Dictionary<string, object?>();
        var schema = new Dictionary<string, object?>();
        var key = new MemoKey(root, schema);
        Assert.Throws<ValueError>(() => budget.Memo<object?>("types", key, 0,
            () => budget.Memo<object?>("types", key, 0, () => null))); // re-entrant key is a cycle
    }

    [Fact]
    public void NewInstance_Is_Monotonic()
    {
        var budget = new WorkBudget();
        Assert.Equal(1, budget.NewInstance());
        Assert.Equal(2, budget.NewInstance());
    }

    [Fact]
    public void Inspect_Accepts_Small_Schemas()
    {
        var budget = new WorkBudget();
        budget.Inspect(new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["a"] = new Dictionary<string, object?> { ["type"] = "string" },
            },
        });
    }

    [Fact]
    public void Inspect_Rejects_Oversized_Text()
    {
        var budget = new WorkBudget();
        var schema = new Dictionary<string, object?> { ["a"] = new string('x', 200 * 1024) };
        Assert.Throws<ValueError>(() => budget.Inspect(schema)); // > 128 KiB of JSON text
    }

    [Fact]
    public void Inspect_Rejects_Deep_Nesting()
    {
        var budget = new WorkBudget();
        object? deep = null;
        for (var i = 0; i < 70; i++) deep = new List<object?> { deep };
        Assert.Throws<ValueError>(() => budget.Inspect(deep)); // reaches depth 65 > 64
    }
}