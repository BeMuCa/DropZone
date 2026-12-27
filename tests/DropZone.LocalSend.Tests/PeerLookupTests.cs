using System.Net;
using DropZone.LocalSend;

namespace DropZone.LocalSend.Tests;

public class PeerLookupTests
{
    [Theory]
    [InlineData("AB12CD34")]
    [InlineData("ab12cd34")]
    public void An_unencrypted_claim_does_not_replace_the_device_added_by_address(string claimed)
    {
        var added = new Peer("Laptop", "AB12CD34", IPAddress.Parse("192.168.1.20"), 53317, "https");
        var claim = new Peer("Laptop", claimed, IPAddress.Parse("192.168.1.66"), 53317, "http");

        var target = new[] { claim }.WithAdded([added]).Find("AB12CD34");

        Assert.Equal(added, target);
    }
}
