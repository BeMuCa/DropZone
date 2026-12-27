using System.Net;
using System.Text.Json;
using DropZone.Cli;
using DropZone.LocalSend;
using DropZone.Mtp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DropZone.LocalSend.Tests;

public sealed class CliTests : IAsyncLifetime
{
    sealed class Phone(params MtpItem[] items) : IPhoneSource
    {
        public int Unread { get; init; }

        public PhoneStatus Status() => items.Length > 0 ? new(true, true, "Phone \"1\"") : PhoneStatus.Absent;

        public void Scan(Action<MtpItem> onItem, IProgress<ScanProgress>? progress, CancellationToken ct)
        {
            progress?.Report(new ScanProgress("Scanning", 0, 1, 0));
            foreach (var item in items) onItem(item);
            progress?.Report(new ScanProgress("done", 1, 1, items.Length, Unread));
        }

        public void CopyTo(MtpItem item, string destinationFile, CancellationToken ct = default) { }
        public byte[]? Thumbnail(MtpItem item) => null;
    }

    readonly string _root = Directory.CreateTempSubdirectory("dropzone-cli-").FullName;
    readonly StringWriter _output = new(), _error = new();
    readonly List<string> _texts = [];
    LocalSendReceiver _receiver = null!;
    Peer _there = null!;
    string? _pin;

    public async Task InitializeAsync()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var identity = SelfSignedCertificate.Create("there");
        var info = DeviceInfo.Desktop("Living room", identity);
        _there = new Peer(info.Alias, info.Fingerprint, IPAddress.Loopback, port, "https");
        _receiver = new LocalSendReceiver(info, identity) { DownloadFolder = () => Path.Combine(_root, "in"), Pin = () => _pin };
        _receiver.TextReceived += t => _texts.Add(t.Text);
        await _receiver.StartAsync(port);
    }

    public async Task DisposeAsync()
    {
        await _receiver.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Here = SelfSignedCertificate.Create("here");

    Task<int> Run(params string[] args) => Run(new Phone(), args);

    Task<int> Run(IPhoneSource phone, params string[] args) =>
        new CliApp(_output, _error, phone, () => (DeviceInfo.Desktop("cli-test", Here), Here),
            (_, _) => Task.FromResult(((IReadOnlyList<Peer>)[_there], (string?)null))).RunAsync(args);

    JsonElement Json() => JsonDocument.Parse(_output.ToString()).RootElement;

    [Theory]
    [InlineData("alias")]
    [InlineData("fingerprint")]
    [InlineData("address")]
    public async Task Sends_files_folders_and_text_to_a_peer_named_in_any_way(string way)
    {
        var peer = way switch
        {
            "alias" => "living ROOM", "fingerprint" => _there.Fingerprint[..10], _ => $"127.0.0.1:{_there.Port}"
        };
        Directory.CreateDirectory(Path.Combine(_root, "Album"));
        File.WriteAllText(Path.Combine(_root, "Album", "b.txt"), "b");
        File.WriteAllText(Path.Combine(_root, "a b.txt"), "a");

        Assert.Equal(0, await Run("send", peer, Path.Combine(_root, "a b.txt"), Path.Combine(_root, "Album")));
        Assert.Equal(0, await Run("text", peer, "--", "--hello"));

        Assert.Equal(["a b.txt", "b.txt"],
            Directory.GetFiles(Path.Combine(_root, "in"), "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order());
        Assert.Equal(["--hello"], _texts);
        Assert.Contains("Sent 2 file(s) to Living room", _output.ToString());
        Assert.Equal("", _error.ToString());
    }

    [Theory]
    [InlineData("https")]
    [InlineData("http")]
    public async Task Discover_finds_a_real_receiver_and_send_reaches_it_by_name(string protocol)
    {
        // All of 127.0.0.x is this PC, so the search runs for real without leaving it.
        await using var plain = WebApplication.CreateSlimBuilder().Build();
        var port = _there.Port;
        if (protocol == "http")
        {
            plain.Urls.Add("http://127.0.0.1:0");
            plain.MapPost(LocalSendProtocol.RegisterPath, () => Results.Json(
                new DeviceInfo { Alias = "Living room", Fingerprint = "plain" }, LocalSendJson.Options));
            await plain.StartAsync();
            port = new Uri(plain.Urls.Single()).Port;
        }

        var app = new CliApp(_output, _error, new Phone(), () => (DeviceInfo.Desktop("cli-test", Here), Here),
            (seconds, token) => PeerLookup.DiscoverAsync(
                DeviceInfo.Desktop("cli-test", Here), Here, seconds, token, () => [IPAddress.Parse("127.0.0.2")], port));

        Assert.Equal(0, await app.RunAsync(["discover", "--json", "--seconds", "1"]));
        Assert.Equal("Living room", Json()[0].GetProperty("alias").GetString());
        Assert.Equal(protocol, Json()[0].GetProperty("protocol").GetString());
        Assert.Equal(1, Json().GetArrayLength());

        if (protocol == "http") return;
        Assert.Equal(0, await app.RunAsync(["text", "Living room", "found you"]));
        Assert.Equal(["found you"], _texts);
    }

    [Fact]
    public async Task A_pin_is_asked_for_and_taken()
    {
        _pin = "1234";

        Assert.Equal(1, await Run("text", "Living room", "hi"));
        Assert.Contains("--pin", _error.ToString());
        Assert.Equal(0, await Run("text", "Living room", "hi", "--pin", "1234"));
        Assert.Single(_texts);
    }

    [Fact]
    public async Task Json_is_all_there_is_on_stdout()
    {
        var phone = new Phone(
            new MtpItem(@"\x\ä.HEIC", "ä.HEIC", 0, new DateTime(2025, 8, 1)), new MtpItem(@"\x\b.MOV", "b.MOV", 7, null));

        Assert.Equal(0, await Run(phone, "scan", "--json"));
        Assert.Equal("ä.HEIC", Json()[0].GetProperty("name").GetString());
        Assert.Equal("2025-08", Json()[0].GetProperty("month").GetString());
        Assert.False(Json()[0].TryGetProperty("size", out _));
        Assert.Equal("video", Json()[1].GetProperty("kind").GetString());

        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await Run(phone, "--json", "status"));
        Assert.True(Json().GetProperty("unlocked").GetBoolean());

        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await Run("discover", "--json", "--seconds", "1"));
        Assert.Equal(_there.Port, Json()[0].GetProperty("port").GetInt32());
        Assert.Equal(_there.Fingerprint, Json()[0].GetProperty("fingerprint").GetString());
    }

    [Fact]
    public async Task Nothing_found_is_still_json_and_exits_1()
    {
        Assert.Equal(1, await Run("scan", "--json"));
        Assert.Equal(0, Json().GetArrayLength());

        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await Run("status", "--json"));
        Assert.False(Json().GetProperty("connected").GetBoolean());
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("send")]
    [InlineData("send", "someone")]
    [InlineData("text", "someone")]
    [InlineData("text", "someone", "two", "words")]
    [InlineData("text", "someone", " ")]
    [InlineData("scan", "extra")]
    [InlineData("discover", "--seconds", "0")]
    [InlineData("discover", "--seconds")]
    [InlineData("text", "someone", "hi", "--seconds", "5")]
    [InlineData("text", "someone", "hi", "--pin")]
    [InlineData("send", "someone", "x", "--json")]
    [InlineData("scan", "--pin", "1")]
    [InlineData("scan", "--jsn")]
    [InlineData("import", "folder", "many")]
    public async Task Wrong_usage_is_explained_and_exits_2(params string[] args)
    {
        Assert.Equal(2, await Run(args));
        Assert.Contains("usage:", _error.ToString());
        Assert.Equal("", _output.ToString());
    }

    [Theory]
    [InlineData("Kitchen", "Visible: Living room")]
    [InlineData("127.0.0.1:1", "No other LocalSend device answers")]
    public async Task An_unknown_peer_exits_1(string peer, string expected)
    {
        Assert.Equal(1, await Run("text", peer, "hi"));
        Assert.Contains(expected, _error.ToString());
    }

    [Fact]
    public async Task A_missing_file_exits_1_and_sends_nothing()
    {
        Assert.Equal(1, await Run("send", "Living room", Path.Combine(_root, "none.txt")));
        Assert.Contains("Not found", _error.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root, "in")));
    }

    [Fact]
    public async Task An_import_exits_1_without_a_phone_or_with_folders_it_could_not_read()
    {
        var photo = new MtpItem(@"\x\a.HEIC", "a.HEIC", 0, new DateTime(2025, 8, 1));

        Assert.Equal(1, await Run("import", Path.Combine(_root, "photos")));
        Assert.Equal(1, await Run(new Phone(photo) { Unread = 2 }, "import", Path.Combine(_root, "photos")));
        Assert.Contains("2 folder(s) could not be read", _error.ToString());
    }

    [Fact]
    public async Task An_import_into_a_folder_another_one_fills_exits_1_and_says_so()
    {
        var photo = new MtpItem(@"\x\a.HEIC", "a.HEIC", 0, new DateTime(2025, 8, 1));

        using (new FileImportLedger(Path.Combine(_root, "photos", ".dropzone-ledger.txt")).Open())
            Assert.Equal(1, await Run(new Phone(photo), "import", Path.Combine(_root, "photos")));
        Assert.Contains("Another import is running", _error.ToString());
        Assert.DoesNotContain("Scanning", _error.ToString());
    }

    [Fact]
    public async Task What_the_other_device_did_not_take_is_not_counted()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "b");
        string[] taken = ["1"];
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath() });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var picky = builder.Build();
        picky.MapPost(LocalSendProtocol.PrepareUploadPath, () => Results.Json(
            new PrepareUploadResponse { SessionId = "s", Files = taken.ToDictionary(id => id, _ => "token") }, LocalSendJson.Options));
        picky.MapPost(LocalSendProtocol.UploadPath, () => Results.Ok());
        await picky.StartAsync();
        _there = _there with { Alias = "Picky", Port = new Uri(picky.Urls.Single()).Port, Protocol = "http" };

        Assert.Equal(1, await Run("send", "Picky", Path.Combine(_root, "a.txt"), Path.Combine(_root, "b.txt")));
        Assert.Contains("Sent 1 of 2 file(s) to Picky", _output.ToString());

        taken = [];
        Assert.Equal(1, await Run("send", "Picky", Path.Combine(_root, "a.txt")));
        Assert.Contains("took nothing of it", _error.ToString());
        Assert.Equal(1, await Run("text", "Picky", new string('x', LocalSendProtocol.MaxMessageBytes + 1)));
        Assert.DoesNotContain("Sent to", _output.ToString());
    }

    [Fact]
    public void A_name_that_fits_several_devices_is_refused_unless_it_is_a_whole_fingerprint()
    {
        Peer Named(string alias, string print) => _there with { Alias = alias, Fingerprint = print };
        Peer[] peers = [Named("ada1", "b1"), Named("x", "ada1"), Named("y", "ada2"), Named("iPhone", "c1"), Named("iPhone", "c2")];

        Assert.Equal("x", peers.Find("ada1")!.Alias);
        Assert.Equal("c2", peers.Find("c2")!.Fingerprint);
        Assert.Equal("y", peers.Find("Y")!.Alias);
        Assert.Throws<InvalidOperationException>(() => new[] { Named("ada1", "b1"), Named("x", "ada12") }.Find("ada1"));
        Assert.Throws<InvalidOperationException>(() => peers.Find("iphone"));
        Assert.Throws<InvalidOperationException>(() => peers.Find("c"));
    }

    [Fact]
    public void A_blank_name_or_a_nameless_device_matches_nobody()
    {
        var nameless = _there with { Alias = null! };

        Assert.Null(new[] { _there }.Find(" "));
        Assert.Equal(_there, new[] { nameless, _there }.Find("Living room"));
    }
}
