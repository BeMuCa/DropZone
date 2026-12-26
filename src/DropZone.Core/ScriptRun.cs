using System.ComponentModel;
using System.Diagnostics;
using System.IO;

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
    readonly OutputTail _output = new();
    volatile bool _stopped;

    internal ScriptRun(ScriptInfo script, string? arguments, Process process)
    {
        Script = script;
        Arguments = string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim();
        _process = process;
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

    public bool IsRunning => !Completion.IsCompleted;

    /// <summary>The end of what the script wrote to stdout and stderr, in the order it arrived.</summary>
    public string Output => _output.ToString();

    public string Status =>
        IsRunning ? "running"
        : _stopped ? "stopped"
        : ExitCode == 0 ? "finished"
        : $"failed, exit code {ExitCode}";

    /// <summary>Ends the script and everything it started.</summary>
    public void Stop()
    {
        if (!IsRunning) return;

        try
        {
            if (_process.HasExited) return;
            _stopped = true;
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It ended by itself in the meantime, which is what was asked for.
        }
    }

    async Task WatchAsync()
    {
        var drained = Task.WhenAll(
            DrainAsync(_process.StandardOutput.BaseStream),
            DrainAsync(_process.StandardError.BaseStream));

        await _process.WaitForExitAsync();
        await Task.WhenAny(drained, Task.Delay(DrainGrace));

        ExitCode = _process.ExitCode;
        Ended = DateTime.Now;
        _ = drained.ContinueWith(_ => _process.Dispose(), TaskScheduler.Default);
    }

    async Task DrainAsync(Stream stream)
    {
        var chunk = new byte[4096];
        try
        {
            while (await stream.ReadAsync(chunk) is > 0 and var read)
                _output.Append(chunk.AsSpan(0, read));
        }
        catch (IOException)
        {
            // The pipe broke with the process; what arrived before stays.
        }
    }
}
