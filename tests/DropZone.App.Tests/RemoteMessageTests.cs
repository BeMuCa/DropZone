using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DropZone.Core;
using DropZone.LocalSend;

namespace DropZone.App.Tests;

/// <summary>Messages as the service gets them, with a real receiver standing in for the phone.</summary>
[Collection("settings folder")]
public sealed class RemoteMessageTests : IAsyncLifetime
{
    readonly string _root = Directory.CreateTempSubdirectory("dropzone-remote-").FullName;
    readonly ConcurrentQueue<string> _onPhone = new();
    TransferService _service = null!;
    LocalSendReceiver _phone = null!;
    DeviceInfo _phoneInfo = null!;

    public async Task InitializeAsync()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            var identity = SelfSignedCertificate.Create("phone");
            _phoneInfo = new DeviceInfo
            {
                Alias = "phone", DeviceType = "mobile", Protocol = "https",
                Port = ((IPEndPoint)probe.LocalEndpoint).Port,
                Fingerprint = SelfSignedCertificate.FingerprintOf(identity)
            };
            _phone = new LocalSendReceiver(_phoneInfo, identity);
        }

        _phone.TextReceived += message => _onPhone.Enqueue(message.Text);
        await _phone.StartAsync(_phoneInfo.Port!.Value);

        Settings.ConfigDirectoryOverride = _root;
        _service = new TransferService(new Settings
        {
            RootFolder = _root, Alias = "remote-test", ReceiveOnStart = false, AllowRemoteScripts = true,
            PairedDevices = [new PairedDevice(_phoneInfo.Fingerprint, "phone")]
        });
    }

    public async Task DisposeAsync()
    {
        await _phone.DisposeAsync();
        await _service.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    Task Say(string text, bool verified = true) =>
        _service.HandleTextAsync(new ReceivedText(text, _phoneInfo, "127.0.0.1", verified));

    async Task<string[]> PhoneGets(int count)
    {
        for (var i = 0; i < 200 && _onPhone.Count < count; i++) await Task.Delay(50);
        return _onPhone.ToArray();
    }

    [Fact]
    public async Task A_remote_start_is_answered_twice_first_started_then_the_end()
    {
        _service.Scripts.Create("loud.cmd", "@for /l %%i in (1,1,3000) do @echo line %%i\r\n@exit /b 7");
        _service.Scripts.SetRemoteEnabled("loud.cmd", true);

        await Say("loud");

        var messages = await PhoneGets(2);
        Assert.Equal("DropZone: started loud.", messages[0]);
        Assert.StartsWith("DropZone: script ended: loud, exit code 7", messages[1]);
        Assert.EndsWith("line 3000", messages[1]);
        Assert.InRange(Encoding.UTF8.GetByteCount(messages[1]), 8000, LocalSendProtocol.MaxMessageBytes);
    }
}
