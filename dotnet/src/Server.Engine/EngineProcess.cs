using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Server.Engine;

// Hosts the engine child process: writes JSON lines to stdin and parses newline-delimited JSON
// events from stdout into a bounded channel. A line over MaxEventBytes or a parse failure is
// fatal (the channel completes and Fatal is set), matching EngineBackend._read.
public sealed class EngineProcess : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly Channel<JsonElement> _events =
        Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _reader;
    private readonly Task _stderr;
    private readonly Action<string>? _stderrSink;
    private volatile string? _fatal;

    public EngineProcess(EngineLaunch launch, IReadOnlyList<string> serveArgs, TimeSpan? flushTimeout = null)
    {
        FlushTimeout = flushTimeout ?? TimeSpan.Zero;
        _stderrSink = launch.StderrSink;
        var psi = new ProcessStartInfo(launch.FileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in launch.PrefixArgs ?? []) psi.ArgumentList.Add(arg);
        foreach (var arg in serveArgs) psi.ArgumentList.Add(arg);
        if (launch.Environment is not null)
        {
            psi.Environment.Clear();
            foreach (var (name, value) in launch.Environment)
                if (value is not null) psi.Environment[name] = value;
        }

        _process = Process.Start(psi) ?? throw new ProtocolError("The engine process could not be started.");
        _stdin = _process.StandardInput;
        _stdin.NewLine = "\n"; // the engine reads newline-delimited JSON (LF), not CRLF
        _reader = Task.Run(ReadLoop);
        _stderr = Task.Run(DrainStderr);
    }

    // Seconds close() waits after closing stdin before it stops the engine (state-disk engines flush).
    public TimeSpan FlushTimeout { get; }
    public string? Fatal => _fatal;
    public ChannelReader<JsonElement> Events => _events.Reader;
    public bool HasExited => _process.HasExited;

    public async Task WriteLineAsync(string json, CancellationToken cancellationToken = default)
    {
        await _stdin.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadLoop()
    {
        try
        {
            var reader = _process.StandardOutput;
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Length > EngineConstants.MaxEventBytes)
                {
                    _fatal = "The engine returned an oversized protocol event. Check its stderr log.";
                    break;
                }
                JsonElement element;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    element = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    _fatal = "The engine returned an invalid protocol event. Check its stderr log.";
                    break;
                }
                await _events.Writer.WriteAsync(element).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // stdin closed / process gone during read: fall through to the stopped message.
        }
        finally
        {
            _fatal ??= "The engine stopped. Check its stderr log.";
            _events.Writer.TryComplete();
        }
    }

    private async Task DrainStderr()
    {
        try
        {
            var reader = _process.StandardError;
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                // stderr is a log only; drained so the pipe never blocks the engine.
                if (_stderrSink is { } sink)
                {
                    try { sink(line); } catch { /* a logging sink must never break the drain */ }
                }
            }
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited && FlushTimeout > TimeSpan.Zero)
            {
                try { _stdin.Close(); } catch (IOException) { }
                if (!_process.WaitForExit((int)FlushTimeout.TotalMilliseconds))
                {
                    try { _process.Kill(entireProcessTree: true); } catch { }
                }
            }
            if (!_process.HasExited)
            {
                try { _process.Kill(entireProcessTree: true); } catch { }
            }
        }
        finally
        {
            _events.Writer.TryComplete();
            try { _process.Dispose(); } catch { }
        }
    }
}
