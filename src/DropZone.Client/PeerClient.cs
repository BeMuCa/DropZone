using System.Security.Cryptography.X509Certificates;
using DropZone.Core;
using DropZone.LocalSend;

namespace DropZone.Client;

public delegate Task<(IReadOnlyList<Peer> Peers, string? BindFailure)> Discover(int seconds, CancellationToken cancellationToken);

/// <summary>
/// Sending from a process that is not the tray app. The running app does it when there is one, so
/// that it lands in the history; otherwise it is done here.
/// </summary>
public sealed class PeerClient(
    Func<(DeviceInfo Self, X509Certificate2 Identity)> whoWeAre, Discover discover,
    string pipeName = DropZoneIpc.PipeName)
{
    public async Task<IpcResponse> SendFilesAsync(
        string peer, IReadOnlyList<string> paths, string? pin, CancellationToken cancellationToken)
    {
        if (paths.Count == 0) return new IpcResponse(false, "No files given.");

        var missing = paths.Where(path => !Path.Exists(path)).ToList();
        if (missing.Count > 0) return new IpcResponse(false, $"Not found: {string.Join(", ", missing)}");

        // The app runs in another folder, where a relative path would mean something else.
        paths = paths.Select(Path.GetFullPath).ToList();

        var answer = await AppBridge.AskAsync(
            "send_files",
            new() { ["peer"] = peer, ["paths"] = string.Join("\n", paths), ["pin"] = pin ?? "" },
            cancellationToken, pipeName);

        return answer ?? await SendHereAsync(peer, async (sender, target) =>
        {
            var result = await sender.SendAsync(target, paths, null, cancellationToken, pin);
            return new IpcResponse(true, $"Sent {result} to {target.Alias} ({target.Address}).", result.Complete);
        }, cancellationToken);
    }

    public async Task<IpcResponse> SendTextAsync(
        string peer, string text, string? pin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text)) return new IpcResponse(false, "Nothing to send.");

        var answer = await AppBridge.AskAsync(
            "send_text", new() { ["peer"] = peer, ["text"] = text, ["pin"] = pin ?? "" }, cancellationToken, pipeName);

        return answer ?? await SendHereAsync(peer, async (sender, target) =>
        {
            await sender.SendTextAsync(target, text, cancellationToken, pin);
            return new IpcResponse(true, $"Sent to {target.Alias}: {text}");
        }, cancellationToken);
    }

    async Task<IpcResponse> SendHereAsync(
        string key, Func<LocalSendSender, Peer, Task<IpcResponse>> send, CancellationToken cancellationToken)
    {
        var (self, identity) = whoWeAre();
        var (peer, problem) = await ResolveAsync(key, self, identity, cancellationToken);
        if (peer is null) return new IpcResponse(false, problem!);

        try
        {
            return await send(new LocalSendSender(self, identity), peer);
        }
        catch (SendRejectedException ex)
        {
            return new IpcResponse(false, $"{peer.Alias} refused: {ex.Message}", PinNeeded: ex is PinRequiredException);
        }
        catch (HttpRequestException ex)
        {
            return new IpcResponse(false, $"Could not reach {peer.Alias} at {peer.BaseUrl}: {ex.Message}");
        }
    }

    async Task<(Peer? Peer, string? Problem)> ResolveAsync(
        string key, DeviceInfo self, X509Certificate2 identity, CancellationToken cancellationToken)
    {
        if (PeerProbe.TryParseEndpoint(key, out var address, out var port))
            return await new PeerProbe(self, identity).FindAsync(address, port) is { } there
                ? (there, null)
                : (null, $"No other LocalSend device answers at {address}:{port}.");

        var (peers, bindFailure) = await discover(3, cancellationToken);

        try
        {
            if (peers.Find(key) is { } match) return (match, null);
        }
        catch (InvalidOperationException ex)
        {
            return (null, ex.Message);
        }

        return (null, peers.Count == 0
            ? "No device answered. Try its IP address." +
              (bindFailure is null ? "" : $" The discovery port is taken by another app: {bindFailure}")
            : $"No device matched \"{key}\". Visible: {string.Join(", ", peers.Select(p => p.Alias))}");
    }
}
