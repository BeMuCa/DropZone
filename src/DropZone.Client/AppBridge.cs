using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using DropZone.Core;

namespace DropZone.Client;

/// <summary>
/// Talks to the running tray app. Whatever the app owns — the receiver, the live peer list, a
/// reply coming back from a peer — is only reachable through it, so tools ask here first and
/// fall back to working in this process wherever that is possible at all.
/// </summary>
public static class AppBridge
{
    /// <summary>Null when the tray app is not running; otherwise whatever it answered.</summary>
    public static async Task<IpcResponse?> AskAsync(
        string command,
        Dictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default,
        string pipeName = DropZoneIpc.PipeName)
    {
        await using var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await pipe.ConnectAsync((int)DropZoneIpc.ConnectTimeout.TotalMilliseconds, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // Not disposed: it holds nothing back, and disposing it throws once the app has gone.
        var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);

        try
        {
            await writer.WriteLineAsync(DropZoneIpc.Write(new IpcRequest(command, arguments)));

            if (await reader.ReadLineAsync(cancellationToken) is { } line) return DropZoneIpc.Read<IpcResponse>(line);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Cut off half way, the same as no answer.
        }

        // Not null: the caller would do the same thing again here, and the app may have done it already.
        return new IpcResponse(false, "The app closed before it answered. It may have carried this out already.");
    }

    public static string Text(IpcResponse response) => response.Ok ? response.Text : $"DropZone: {response.Text}";

    public const string AppNotRunning =
        "DropZone is not running, and this needs it — only the app holds the receiver and the live peer list. " +
        "Start DropZone from the Start Menu and try again.";
}
