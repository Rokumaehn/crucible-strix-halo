namespace Server.Engine;

// How to launch the engine. FileName is the executable; PrefixArgs come before the "serve"
// arguments (empty in production; a fake-engine script path in tests). Environment, when set,
// replaces the inherited environment (already filtered by EngineEnvironment). StderrSink, when set,
// receives each engine stderr line (the engine's log; the protocol itself runs over stdin/stdout).
public sealed record EngineLaunch(
    string FileName,
    IReadOnlyList<string>? PrefixArgs = null,
    IReadOnlyDictionary<string, string?>? Environment = null,
    Action<string>? StderrSink = null);
