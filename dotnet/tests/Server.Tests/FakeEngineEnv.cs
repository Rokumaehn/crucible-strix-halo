namespace Server.Tests;

// Resets the process-global FAKE_* environment the fake engines read at startup. The assembly runs
// sequentially, but the environment persists between test classes: a leaked script (FAKE_TOKENS) or
// mode would change another class's fake engine.
internal static class FakeEngineEnv
{
    public static void Clear()
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>()
                     .Where(name => name.StartsWith("FAKE_", StringComparison.Ordinal)).ToArray())
            Environment.SetEnvironmentVariable(name, null);
    }
}