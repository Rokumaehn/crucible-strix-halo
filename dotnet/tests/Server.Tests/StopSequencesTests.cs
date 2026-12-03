using System.Text.Json;
using Server.Model;
using Xunit;

namespace Server.Tests;

public class StopSequencesTests
{
    [Fact]
    public void No_Sequences_Passes_Text_Through()
    {
        var filter = new StopFilter([]);
        Assert.Equal("hello world", filter.Feed("hello world"));
        Assert.Equal("", filter.Flush());
        Assert.False(filter.Stopped);
    }

    [Fact]
    public void Stop_Cuts_At_Match()
    {
        var filter = new StopFilter(["###"]);
        Assert.Equal("Hello ", filter.Feed("Hello ### world"));
        Assert.True(filter.Stopped);
        Assert.Equal("###", filter.Matched);
        Assert.Equal("", filter.Feed("more"));
    }

    [Fact]
    public void Partial_Match_Is_Held_Across_Chunks()
    {
        var filter = new StopFilter(["cde"]);
        Assert.Equal("ab", filter.Feed("abc"));   // holds the trailing "c"
        Assert.Equal("", filter.Feed("def"));      // completes "cde": nothing emitted
        Assert.True(filter.Stopped);
        Assert.Equal("cde", filter.Matched);
    }

    [Fact]
    public void Held_Prefix_Releases_On_Flush()
    {
        var filter = new StopFilter(["yz"]);
        Assert.Equal("ab", filter.Feed("ab"));
        Assert.Equal("", filter.Feed("y"));        // holds a possible "yz" start
        Assert.Equal("y", filter.Flush());         // never completed: release it
        Assert.False(filter.Stopped);
    }

    [Fact]
    public void Earliest_Start_Wins()
    {
        var filter = new StopFilter(["ab", "bc"]);
        Assert.Equal("x", filter.Feed("xabc"));    // "ab" starts before "bc"
        Assert.Equal("ab", filter.Matched);
    }

    [Fact]
    public void Validate_Accepts_And_Rejects()
    {
        Assert.Empty(StopSequences.Validate(null));
        Assert.Equal(["x"], StopSequences.Validate(Element("\"x\"")));
        Assert.Equal(["a", "b"], StopSequences.Validate(Element("[\"a\",\"b\"]")));
        Assert.Throws<ApiError>(() => StopSequences.Validate(Element("[\"a\",\"b\",\"c\",\"d\",\"e\"]")));
        Assert.Throws<ApiError>(() => StopSequences.Validate(Element("[\"\"]")));
        Assert.Throws<ApiError>(() => StopSequences.Validate(Element("3")));
    }

    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
