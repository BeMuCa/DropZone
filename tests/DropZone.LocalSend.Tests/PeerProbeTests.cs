using System.Net;
using System.Security.Cryptography.X509Certificates;
using DropZone.LocalSend;

namespace DropZone.LocalSend.Tests;

public class PeerProbeTests
{
    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData(" 10.0.0.1 ", true)]
    [InlineData("192.168.120", false)]
    [InlineData("1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_complete_ipv4_address_is_taken(string? text, bool expected) =>
        Assert.Equal(expected, PeerProbe.TryParseAddress(text, out _));

    static DeviceInfo Info(X509Certificate2 identity, string alias) => new()
    {
        Alias = alias, DeviceType = "desktop", Protocol = "https",
        Fingerprint = SelfSignedCertificate.FingerprintOf(identity)
    };

    [Fact]
    public async Task Finds_another_device_but_never_this_one()
    {
        var port = FreePort();
        var there = SelfSignedCertificate.Create("there");
        var here = SelfSignedCertificate.Create("here");

        await using var receiver = new LocalSendReceiver(Info(there, "there"), there);
        await receiver.StartAsync(port);

        Assert.Equal("there", (await new PeerProbe(Info(here, "here"), here).FindAsync(IPAddress.Loopback, port))?.Alias);
        Assert.Null(await new PeerProbe(Info(there, "there"), there).FindAsync(IPAddress.Loopback, port));
    }

    [Fact]
    public async Task A_message_carries_an_address_that_can_be_answered()
    {
        var port = FreePort();
        var there = SelfSignedCertificate.Create("there");
        var here = SelfSignedCertificate.Create("here");
        ReceivedText? got = null;

        await using var receiver = new LocalSendReceiver(Info(there, "there"), there);
        receiver.TextReceived += text => got = text;
        await receiver.StartAsync(port);
        await new LocalSendSender(Info(here, "here"), here).SendTextAsync(
            new Peer("there", SelfSignedCertificate.FingerprintOf(there), IPAddress.Loopback, port, "https"), "hi");

        Assert.Equal("127.0.0.1", got?.RemoteAddress);
    }

    [Fact]
    public void A_claim_without_encryption_does_not_replace_a_proven_device()
    {
        var self = SelfSignedCertificate.Create("self");
        using var discovery = new PeerDiscovery(Info(self, "self"), new PeerProbe(Info(self, "self"), self), () => [], FreePort());
        var news = 0;
        discovery.PeerFound += _ => news++;
        var claim = new Peer("phone", "abc", IPAddress.Parse("10.0.0.66"), 53317, "http");
        var proven = claim with { Address = IPAddress.Parse("10.0.0.5"), Protocol = "https" };

        discovery.Observe(claim);
        discovery.Observe(proven);
        discovery.Observe(claim);
        discovery.Observe(proven);

        Assert.Equal(proven, discovery.Peers.Single());
        Assert.Equal(2, news);

        discovery.Observe(claim, chosen: true);
        Assert.Equal(claim, discovery.Peers.Single());
    }

    static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
