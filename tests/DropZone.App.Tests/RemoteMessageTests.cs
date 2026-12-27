using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DropZone.Core;
using DropZone.LocalSend;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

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
    public async Task A_phone_that_fails_is_not_asked_again()
    {
        _service.Scripts.Create("quick.cmd", "@echo done");
        _service.Scripts.SetRemoteEnabled("quick.cmd", true);
        var refusals = 0;
        _phone.Pin = () => throw new InvalidOperationException($"unavailable {++refusals}");

        await Say("quick");
        await Task.Delay(1500);
        _phone.Pin = () => null;
        await Task.Delay(500);

        Assert.Equal(2, refusals);
        Assert.Empty(_onPhone);
    }

    [Fact]
    public async Task A_busy_phone_gets_the_report_a_little_later()
    {
        _service.Scripts.Create("quick.cmd", "@echo done");
        _service.Scripts.SetRemoteEnabled("quick.cmd", true);

        // Takes "started", is busy showing it, then takes the report.
        var answers = new Queue<int>([204, 409, 204]);
        var asked = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath() });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var phone = builder.Build();
        phone.MapPost(LocalSendProtocol.PrepareUploadPath, async (HttpContext context) =>
        {
            var request = await context.Request.ReadFromJsonAsync<PrepareUploadRequest>(LocalSendJson.Options);
            asked.Enqueue(request!.Files.Values.Single().Preview!);
            context.Response.StatusCode = answers.Dequeue();
        });
        await phone.StartAsync();

        await _service.HandleTextAsync(new ReceivedText("quick", new DeviceInfo
        {
            Alias = "phone", Fingerprint = _phoneInfo.Fingerprint, Protocol = "http", Port = new Uri(phone.Urls.Single()).Port
        }, "127.0.0.1", true));
        for (var i = 0; i < 200 && asked.Count < 3; i++) await Task.Delay(50);

        Assert.Equal("DropZone: started quick.", asked.First());
        Assert.Equal(3, asked.Count);
        Assert.All(asked.Skip(1), text => Assert.StartsWith("DropZone: script ended: quick, exit code 0", text));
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

    async Task SendFromPhoneAsync(string name)
    {
        // The service holds the real port only while the app runs, so the finished transfer is handed over directly.
        var folder = Path.Combine(_service.Settings.ReceivedFolder, "2026-01-01 10-00-00 phone");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path, name);
        _service.OnTransferCompleted(new CompletedTransfer("s", _phoneInfo,
            [new ReceivedFile(new FileDto { FileName = name, Size = 1 }, path, "s", _phoneInfo, true)], folder, true));
    }

    [Fact]
    public async Task A_paired_phone_names_the_folder_of_what_it_sent()
    {
        await SendFromPhoneAsync("contract.pdf");

        await Say("folder Contracts");

        Assert.Equal("DropZone: 1 file(s) moved to Contracts.", (await PhoneGets(1)).Single());
        Assert.True(File.Exists(Path.Combine(_service.Settings.ReceivedFolder, "Contracts", "contract.pdf")));
        Assert.EndsWith("Contracts", _service.History.Entries.Single(e => e.Files.Count > 0).Folder);
        Assert.Contains(_service.History.Entries, e => e.Text == "folder Contracts");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_message_can_be_the_first_thing_to_pair_for(bool yes)
    {
        _service.Settings.PairedDevices.Clear();
        _service.AskPerson = (_, _) => Task.FromResult(yes);
        await SendFromPhoneAsync("contract.pdf");

        await Say("folder Contracts");

        Assert.Equal(yes, _service.Settings.IsPaired(_phoneInfo.Fingerprint));
        Assert.Equal(yes, File.Exists(Path.Combine(_service.Settings.ReceivedFolder, "Contracts", "contract.pdf")));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Without_pairing_or_proof_it_is_only_a_message(bool paired, bool verified)
    {
        if (!paired) _service.Settings.PairedDevices.Clear();
        await SendFromPhoneAsync("contract.pdf");

        await Say("folder Contracts", verified);

        Assert.False(Directory.Exists(Path.Combine(_service.Settings.ReceivedFolder, "Contracts")));
        Assert.Contains(_service.History.Entries, e => e.Text == "folder Contracts");
    }

    [Theory]
    [InlineData(true, true, true, 1)]
    [InlineData(false, true, true, 0)]
    [InlineData(true, false, true, 0)]
    [InlineData(true, true, false, 0)]
    public async Task Text_goes_into_the_clipboard_only_when_wanted_and_from_a_paired_device(
        bool on, bool paired, bool verified, int expected)
    {
        var clipboard = new List<string>();
        _service.ToClipboard = clipboard.Add;
        _service.Settings.ReceivedTextToClipboard = on;
        if (!paired) _service.Settings.PairedDevices.Clear();

        await Say("https://example.com", verified);
        await Say("DropZone: started Timer.", verified);

        Assert.Equal(expected, clipboard.Count);
        Assert.Contains(_service.History.Entries, e => e.Text == "https://example.com");
    }

    [Fact]
    public async Task The_clipboard_is_sent_as_text_or_as_a_png_file()
    {
        var phone = new Peer("phone", _phoneInfo.Fingerprint, IPAddress.Loopback, _phoneInfo.Port!.Value, "https");
        _phone.DownloadFolder = () => Path.Combine(_root, "phone");

        Assert.Equal("text", await _service.SendClipboardAsync(phone, new ClipboardContent([], "words"), null, default));
        Assert.Equal("image", await _service.SendClipboardAsync(phone, new ClipboardContent([], Png: [1, 2, 3]), null, default));

        Assert.Equal("words", (await PhoneGets(1)).Single());
        var picture = Directory.GetFiles(Path.Combine(_root, "phone"), "Clipboard *.png", SearchOption.AllDirectories).Single();
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(picture));
        Assert.False(Directory.Exists(_service.History.Entries.First(e => e.Files.Count > 0).Folder)); // the temporary copy
    }

    [Fact]
    public async Task Without_a_visible_last_recipient_the_clipboard_goes_nowhere()
    {
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.FindLastRecipientAsync(default));
        Assert.Contains("No device", none.Message);

        _service.RememberRecipient(new Peer("phone", _phoneInfo.Fingerprint, IPAddress.Loopback, 1, "https"));
        Assert.Equal("phone", Settings.Load().SendClipboardTo?.Alias);

        var gone = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.FindLastRecipientAsync(default));
        Assert.Contains("phone is not visible", gone.Message);
    }
}
