using System.Text;

namespace DropZone.Core;

/// <summary>
/// How a run went, as the text another device or an agent gets to read. It has to fit a message,
/// so the output is cut from the front: how it ended is what matters.
/// </summary>
public static class ScriptReport
{
    /// <summary>
    /// Starts every report of a finished run. The device that asked recognises it by this, because
    /// it can arrive while that device waits for the answer to a different question.
    /// </summary>
    public const string EndedPrefix = "DropZone: script ended: ";

    public static bool IsEndReport(string message) => message.StartsWith(EndedPrefix, StringComparison.Ordinal);

    public static string Of(ScriptRun run, int maxBytes)
    {
        var head = run.IsRunning
            ? $"DropZone: script still running: {run.Script.DisplayName}"
            : $"{EndedPrefix}{run.Script.DisplayName}, {(run.Stopped ? "stopped, " : "")}exit code {run.ExitCode}";

        return Fit(head, run.Output.Trim(), maxBytes);
    }

    internal static string Fit(string head, string output, int maxBytes)
    {
        const string Cut = "…";
        head += output.Length == 0 ? "\n\n(no output)" : "\n\n";
        if (output.Length == 0) return head;

        var room = maxBytes - Encoding.UTF8.GetByteCount(head);
        if (Encoding.UTF8.GetByteCount(output) <= room) return head + output;

        room -= Encoding.UTF8.GetByteCount(Cut);
        var start = output.Length;
        foreach (var rune in output.EnumerateRunes().Reverse())
        {
            if ((room -= rune.Utf8SequenceLength) < 0) break;
            start -= rune.Utf16SequenceLength;
        }

        return head + Cut + output[start..];
    }
}
