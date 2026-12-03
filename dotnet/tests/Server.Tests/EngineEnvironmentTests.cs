using Server.Engine;
using Xunit;

namespace Server.Tests;

// RA-15: the engine environment fails closed - only allow-listed CRUCIBLE_* switches survive,
// server-only variables never reach the engine, and non-CRUCIBLE_* names pass through.
public class EngineEnvironmentTests
{
    [Fact]
    public void Filter_Keeps_Allowlist_Drops_Other_Switches()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["PATH"] = "C:\\x",
            ["FAKE_CONTEXT"] = "32",
            ["CRUCIBLE_WARMUP"] = "0",          // allow-listed
            ["CRUCIBLE_FOO"] = "1",             // not allow-listed -> dropped + reported
            ["CRUCIBLE_ALLOWED_HOSTS"] = "*",   // server setting -> dropped, not reported
            ["CRUCIBLE_NO_UPDATE_CHECK"] = "1", // server-only -> dropped, not reported
        };

        var (kept, reported) = EngineEnvironment.Filter(env);

        Assert.True(kept.ContainsKey("PATH"));
        Assert.True(kept.ContainsKey("FAKE_CONTEXT"));
        Assert.True(kept.ContainsKey("CRUCIBLE_WARMUP"));
        Assert.False(kept.ContainsKey("CRUCIBLE_FOO"));
        Assert.False(kept.ContainsKey("CRUCIBLE_ALLOWED_HOSTS"));
        Assert.False(kept.ContainsKey("CRUCIBLE_NO_UPDATE_CHECK"));
        Assert.Equal(new[] { "CRUCIBLE_FOO" }, reported);
    }
}
