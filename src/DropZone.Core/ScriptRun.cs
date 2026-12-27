using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace DropZone.Core;

/// <summary>
/// One start of a script: what it printed, how it ended, and the way to end it early. Output is
/// drained for as long as anything writes it — a pipe nobody empties blocks the script.
/// </summary>
public sealed class ScriptRun
{
    /// <summary>
    /// A script can leave something behind that inherited its output ("start notepad"), and then
    /// the pipe never closes. The run counts as over once the script itself is gone.
    /// </summary>
    static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(1);

    readonly Process _process;
    readonly Task _connected;
    readonly Stream[] _outputs;
    readonly OutputTail _output = new();
    volatile bool _stopped;

    internal ScriptRun(ScriptInfo script, string? arguments, Process process, Task connected, params Stream[] outputs)
    {
        Script = script;
        Arguments = string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim();
        _process = process;
        _connected = connected;
        _outputs = outputs;
        Completion = Task.Run(WatchAsync);
    }

    public ScriptInfo Script { get; }
    public string? Arguments { get; }
    public DateTime Started { get; } = DateTime.Now;
    public DateTime? Ended { get; private set; }

    /// <summary>Null while running.</summary>
    public int? ExitCode { get; private set; }

    /// <summary>Finishes when the script has ended, however it ended. Never fails.</summary>
    public Task Completion { get; }

    /// <summary>Ended from here rather than by itself.</summary>
    public bool Stopped => _stopped;

    public bool IsRunning => !Completion.IsCompleted;

    /// <summary>The end of what the script wrote to stdout and stderr, in the order it arrived.</summary>
    public string Output => _output.ToString();

    public string Status =>
        IsRunning ? "running"
        : _stopped ? "stopped"
        : ExitCode == 0 ? "finished"
        : $"failed, exit code {ExitCode}";

    /// <summary>Returns when the script has ended or the seconds (at most 600) are up, whichever is first.</summary>
    public async Task WaitAsync(int seconds, CancellationToken cancellationToken) =>
        await Task.WhenAny(Completion, Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 600)), cancellationToken));

    /// <summary>Ends the script and everything it started. False when it had already ended, or could not be ended.</summary>
    public bool Stop()
    {
        try
        {
            if (!IsRunning || _process.HasExited) return false;
            _stopped = true; // before the kill, so that whoever waits for the end sees why
            _process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            return _stopped = false;
        }
    }

    async Task WatchAsync()
    {
        var drained = Task.WhenAll(_outputs.Select(DrainAsync));

        await _process.WaitForExitAsync();
        await Task.WhenAny(drained, Task.Delay(DrainGrace));

        ExitCode = _process.ExitCode;
        Ended = DateTime.Now;
        _ = drained.ContinueWith(_ => _process.Dispose(), TaskScheduler.Default);

        // A batch file that never got to open its output will not do so any more.
        foreach (var pipe in _outputs.OfType<NamedPipeServerStream>().Where(p => !p.IsConnected)) pipe.Dispose();
    }

    async Task DrainAsync(Stream stream)
    {
        var chunk = new byte[4096];
        try
        {
            await _connected;
            while (await stream.ReadAsync(chunk) is > 0 and var read)
                _output.Append(chunk.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The pipe broke with the process; what arrived before stays.
        }
        finally
        {
            stream.Dispose();
        }
    }
}
