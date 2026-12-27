using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace DropZone.LocalSend;

/// <summary>
/// Finds devices by asking addresses directly, for networks that swallow multicast and for
/// answering an announcement the way the protocol wants it: with a register request.
/// </summary>
public sealed class PeerProbe(DeviceInfo self, X509Certificate2 identity)
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    const int ConcurrentProbes = 64;

    /// <summary>Null when nothing that speaks LocalSend answers there.</summary>
    public async Task<Peer?> AskAsync(
        IPAddress address, int port = LocalSendProtocol.DefaultPort, string protocol = "https",
        CancellationToken cancellationToken = default)
    {
        string? proven = null;
        using var http = PeerHttp.Create(identity, null, Timeout, fingerprint => proven = fingerprint);

        try
        {
            using var response = await http.PostAsJsonAsync(
                $"{protocol}://{address}:{port}{LocalSendProtocol.RegisterPath}", self,
                LocalSendJson.Options, cancellationToken);

            if (!response.IsSuccessStatusCode) return null;

            var info = await response.Content.ReadFromJsonAsync<DeviceInfo>(LocalSendJson.Options, cancellationToken);
            return info is null ? null : new Peer(info.Alias, proven ?? info.Fingerprint, address, port, protocol);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException ||
                                   ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// A complete IPv4 address, which is all discovery handles. IPAddress alone would also take
    /// "192.168.120" and quietly mean 192.168.0.120.
    /// </summary>
    public static bool TryParseAddress(string? text, out IPAddress address) =>
        IPAddress.TryParse(text?.Trim(), out address!) &&
        address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == text!.Trim();

    /// <summary>An address as above with an optional :port.</summary>
    public static bool TryParseEndpoint(string? text, out IPAddress address, out int port)
    {
        var parts = (text ?? "").Split(':');
        port = LocalSendProtocol.DefaultPort;

        return TryParseAddress(parts[0], out address) &&
               (parts.Length == 1 || (parts.Length == 2 && int.TryParse(parts[1], out port) && port is > 0 and < 65536));
    }

    /// <summary>
    /// Asks one address over https and, for devices with encryption switched off, over http. This PC
    /// itself and a device without a fingerprint do not count: neither can be sent to.
    /// </summary>
    public async Task<Peer?> FindAsync(IPAddress address, int port = LocalSendProtocol.DefaultPort)
    {
        var peer = await AskAsync(address, port) ?? await AskAsync(address, port, "http");

        return peer is null || string.IsNullOrEmpty(peer.Fingerprint) ||
               peer.Fingerprint.Equals(self.Fingerprint, StringComparison.OrdinalIgnoreCase)
            ? null
            : peer;
    }

    /// <summary>
    /// Asks every other address in the /24 around each given one, over https and http at once: one after
    /// the other would double the wait for every address nobody has.
    /// </summary>
    public async Task<IReadOnlyList<Peer>> ScanSubnetsAsync(
        IEnumerable<IPAddress> localAddresses, CancellationToken cancellationToken = default,
        int port = LocalSendProtocol.DefaultPort)
    {
        var found = new ConcurrentBag<Peer>();

        await Parallel.ForEachAsync(
            HostsAround(localAddresses),
            new ParallelOptions { MaxDegreeOfParallelism = ConcurrentProbes, CancellationToken = cancellationToken },
            async (address, token) =>
            {
                var encrypted = AskAsync(address, port, cancellationToken: token);
                var plain = AskAsync(address, port, "http", token);
                await Task.WhenAll(encrypted, plain);
                if ((await encrypted ?? await plain) is { } peer) found.Add(peer);
            });

        return found.ToList();
    }

    public static IReadOnlyList<IPAddress> HostsAround(IEnumerable<IPAddress> localAddresses)
    {
        var own = localAddresses.ToHashSet();

        return own
            .Select(a => a.GetAddressBytes())
            .DistinctBy(b => (b[0], b[1], b[2]))
            .SelectMany(b => Enumerable.Range(1, 254).Select(host => new IPAddress([b[0], b[1], b[2], (byte)host])))
            .Where(a => !own.Contains(a))
            .ToList();
    }
}
