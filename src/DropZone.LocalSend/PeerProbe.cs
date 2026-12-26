using System.Collections.Concurrent;
using System.Net;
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
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
                                   ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Asks one address over https and, for devices with encryption switched off, over http.</summary>
    public async Task<Peer?> FindAsync(IPAddress address, int port = LocalSendProtocol.DefaultPort) =>
        await AskAsync(address, port) ?? await AskAsync(address, port, "http");

    /// <summary>Asks every other address in the /24 around each given one.</summary>
    public async Task<IReadOnlyList<Peer>> ScanSubnetsAsync(
        IEnumerable<IPAddress> localAddresses, CancellationToken cancellationToken = default)
    {
        var found = new ConcurrentBag<Peer>();

        await Parallel.ForEachAsync(
            HostsAround(localAddresses),
            new ParallelOptions { MaxDegreeOfParallelism = ConcurrentProbes, CancellationToken = cancellationToken },
            async (address, token) =>
            {
                if (await AskAsync(address, cancellationToken: token) is { } peer) found.Add(peer);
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
