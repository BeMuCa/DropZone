using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace DropZone.LocalSend;

/// <summary>Finding a device by what a person or an agent calls it.</summary>
public static class PeerLookup
{
    /// <summary>
    /// By fingerprint, its start, or alias. A device chooses its alias itself, so it could call itself like
    /// the fingerprint of another: only the whole fingerprint wins over an alias.
    /// </summary>
    /// <exception cref="InvalidOperationException">Several devices fit; picking one could send to the wrong person.</exception>
    public static Peer? Find(this IEnumerable<Peer> peers, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        var known = peers.ToList();
        if (known.Find(p => p.Fingerprint.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;

        var fits = known.Where(p =>
            string.Equals(p.Alias, key, StringComparison.OrdinalIgnoreCase) ||
            p.Fingerprint.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();

        return fits.Count <= 1
            ? fits.FirstOrDefault()
            : throw new InvalidOperationException(
                $"\"{key}\" fits several devices, use more of a fingerprint: " +
                string.Join(", ", fits.Select(p => $"{p.Alias} at {p.Address} ({p.Fingerprint})")));
    }

    /// <summary>
    /// Devices found on the network together with those added by address. Without encryption a fingerprint
    /// is only a claim, so it does not stand in for the encrypted device it belongs to.
    /// </summary>
    public static IReadOnlyList<Peer> WithAdded(this IEnumerable<Peer> found, IEnumerable<Peer> added) =>
        found.Concat(added).GroupBy(peer => peer.Fingerprint, StringComparer.OrdinalIgnoreCase)
            .Select(same => same.FirstOrDefault(peer => peer.Protocol == "https") ?? same.First())
            .ToList();

    /// <summary>
    /// Announces us and listens for a while, for a process that does not listen all the time. Devices
    /// answer to the port of the receiver, which belongs to the tray app if it runs, so this also asks
    /// every address around ours.
    /// </summary>
    public static async Task<(IReadOnlyList<Peer> Peers, string? BindFailure)> DiscoverAsync(
        DeviceInfo self, X509Certificate2 identity, int seconds, CancellationToken cancellationToken,
        Func<IReadOnlyList<IPAddress>>? interfaces = null, int port = LocalSendProtocol.DefaultPort)
    {
        interfaces ??= PeerDiscovery.UsableInterfaceAddresses;
        var probe = new PeerProbe(self, identity);
        using var discovery = new PeerDiscovery(self, probe, interfaces, port);
        discovery.Start();
        await discovery.AnnounceAsync();

        var listening = Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 30)), cancellationToken);
        foreach (var peer in await probe.ScanSubnetsAsync(interfaces(), cancellationToken, port))
            discovery.Observe(peer);

        await listening;
        return (discovery.Peers.ToList(), discovery.BindFailure);
    }
}
