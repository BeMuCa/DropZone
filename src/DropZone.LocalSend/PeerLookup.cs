using System.Security.Cryptography.X509Certificates;

namespace DropZone.LocalSend;

/// <summary>Finding a device by what a person or an agent calls it.</summary>
public static class PeerLookup
{
    /// <summary>By alias, else by the start of the fingerprint.</summary>
    /// <exception cref="InvalidOperationException">Several devices fit; picking one could send to the wrong person.</exception>
    public static Peer? Find(this IEnumerable<Peer> peers, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        var known = peers.ToList();
        var fits = known.Where(p => string.Equals(p.Alias, key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (fits.Count == 0) fits = known.Where(p => p.Fingerprint.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();

        return fits.Count <= 1
            ? fits.FirstOrDefault()
            : throw new InvalidOperationException(
                $"\"{key}\" fits several devices, use the start of a fingerprint: " +
                string.Join(", ", fits.Select(p => $"{p.Alias} at {p.Address} ({p.ShortFingerprint})")));
    }

    /// <summary>
    /// Announces us and listens for a while, for a process that does not listen all the time. Devices
    /// answer to the port of the receiver, which belongs to the tray app if it runs, so this also asks
    /// every address around ours.
    /// </summary>
    public static async Task<(IReadOnlyList<Peer> Peers, string? BindFailure)> DiscoverAsync(
        DeviceInfo self, X509Certificate2 identity, int seconds, CancellationToken cancellationToken)
    {
        var probe = new PeerProbe(self, identity);
        using var discovery = new PeerDiscovery(self, probe);
        discovery.Start();
        await discovery.AnnounceAsync();

        var listening = Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 30)), cancellationToken);
        foreach (var peer in await probe.ScanSubnetsAsync(PeerDiscovery.UsableInterfaceAddresses(), cancellationToken))
            discovery.Observe(peer);

        await listening;
        return (discovery.Peers.ToList(), discovery.BindFailure);
    }
}
