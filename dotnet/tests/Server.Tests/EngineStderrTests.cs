using Server.Engine;
using Xunit;

namespace Server.Tests;

// The engine's stderr is its log; EngineProcess must forward each line to the launch's StderrSink
// while still draining the pipe (so a chatty engine never deadlocks on a full stderr buffer).
public class EngineStderrTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !(dir.Name == "dotnet" && Directory.Exists(Path.Combine(dir.Parent!.FullName, "server"))))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.Parent!.FullName;
    }

    private static string PythonPath => Path.Combine(RepoRoot(), ".venv", "Scripts", "python.exe");

    [Fact]
    public async Task Stderr_Lines_Are_Forwarded_To_The_Sink()
    {
        var seen = new List<string>();
        var gate = new object();
        var script =
            "import sys\n" +
            "print('engine-said-hello', file=sys.stderr); sys.stderr.flush()\n" +
            "print('{\"event\":\"ready\"}'); sys.stdout.flush()\n";

        var launch = new EngineLaunch(PythonPath, ["-c", script], StderrSink: line => { lock (gate) seen.Add(line); });
        using var process = new EngineProcess(launch, []);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = await process.Events.ReadAsync(cts.Token);
        Assert.Equal("ready", ready.GetProperty("event").GetString());

        var forwarded = false;
        for (var i = 0; i < 300 && !forwarded; i++)
        {
            lock (gate) forwarded = seen.Any(l => l.Contains("engine-said-hello"));
            if (!forwarded) await Task.Delay(10);
        }
        Assert.True(forwarded, "the engine stderr line never reached the sink");
    }
}
