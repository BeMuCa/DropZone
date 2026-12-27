using System.Security.Cryptography.X509Certificates;

namespace DropZone.LocalSend;

/// <summary>Finding a device by what a person or an agent calls it.</summary>
public static class PeerLookup
{
    /// <summary>By alias, or by the start of the fingerprint.</summary>
    public static Peer? Find(this IEnumerable<Peer> peers, string key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : peers.FirstOrDefault(p =>
                string.Equals(p.Alias, key, StringComparison.OrdinalIgnoreCase) ||
                p.Fingerprint.StartsWith(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Announces us and listens for a while, for a process that does not listen all the time. With the
    /// discovery port taken, usually by the tray app, it asks every address around ours instead.
    /// </summary>
    public static async Task<(IReadOnlyList<Peer> Peers, string? BindFailure)> DiscoverAsync(
        DeviceInfo self, X509Certificate2 identity, int seconds, CancellationToken cancellationToken)
    {
        var probe = new PeerProbe(self, identity);
        using var discovery = new PeerDiscovery(self, probe);
        discovery.Start();
        await discovery.AnnounceAsync();

        var listening = Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 30)), cancellationToken);
        if (!discovery.CanListen)
            foreach (var peer in await probe.ScanSubnetsAsync(PeerDiscovery.UsableInterfaceAddresses(), cancellationToken))
                discovery.Observe(peer);

        await listening;
        return (discovery.Peers.ToList(), discovery.BindFailure);
    }
}
