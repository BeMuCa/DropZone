using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using DropZone.LocalSend;

namespace DropZone.LocalSend.Tests;

/// <summary>
/// Drives the real Kestrel receiver over loopback with the real sender, so the wire format,
/// session handshake and token checks are all exercised end to end.
/// </summary>
public sealed class TransferRoundTripTests : IAsyncLifetime
{
    // A free port per run, so two checkouts can run their tests at the same time.
    static readonly int Port = FreePort();

    static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 SenderIdentity =
        SelfSignedCertificate.Create("sender");

    LocalSendReceiver _receiver = null!;
    string _downloadFolder = null!;
    DeviceInfo _receiverInfo = null!;

    public async Task InitializeAsync()
    {
        var certificate = SelfSignedCertificate.Create("dropzone-test");

        _receiverInfo = new DeviceInfo
        {
            Alias = "test-receiver",
            DeviceModel = "Windows",
            DeviceType = "desktop",
            Fingerprint = SelfSignedCertificate.FingerprintOf(certificate),
            Port = Port,
            Protocol = "https",
            Download = false
        };

        _downloadFolder = Directory.CreateTempSubdirectory("dropzone-test-").FullName;

        _receiver = new LocalSendReceiver(_receiverInfo, certificate) { DownloadFolder = () => _downloadFolder };
        await _receiver.StartAsync(Port);
    }

    public async Task DisposeAsync()
    {
        await _receiver.DisposeAsync();
        try { Directory.Delete(_downloadFolder, recursive: true); } catch (IOException) { }
    }

    Peer ReceiverPeer => new("test-receiver", _receiverInfo.Fingerprint, IPAddress.Loopback, Port, "https");

    static DeviceInfo SenderInfo() => new()
    {
        Alias = "test-sender",
        DeviceModel = "Windows",
        DeviceType = "desktop",
        Fingerprint = SelfSignedCertificate.FingerprintOf(SenderIdentity),
        Port = 53319,
        Protocol = "https"
    };

    static string WriteTempFile(byte[] payload, string name)
    {
        var path = Path.Combine(Path.GetTempPath(), name);
        File.WriteAllBytes(path, payload);
        return path;
    }

    [Fact]
    public async Task Transfers_a_file_byte_for_byte()
    {
        var payload = RandomNumberGenerator.GetBytes(256 * 1024);
        var source = WriteTempFile(payload, $"dropzone-{Guid.NewGuid():N}.bin");

        var arrived = new TaskCompletionSource<ReceivedFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        _receiver.FileReceived += f => arrived.TrySetResult(f);

        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);
        await sender.SendAsync(ReceiverPeer, [source]);

        var received = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(payload, await File.ReadAllBytesAsync(received.SavedPath));
        Assert.Equal(Path.GetFileName(source), Path.GetFileName(received.SavedPath));
        File.Delete(source);
    }

    [Fact]
    public async Task Transfers_several_files_and_reports_progress()
    {
        var sources = Enumerable.Range(0, 3)
            .Select(i => WriteTempFile(RandomNumberGenerator.GetBytes(8 * 1024), $"dropzone-multi-{i}-{Guid.NewGuid():N}.bin"))
            .ToList();

        var count = 0;
        _receiver.FileReceived += _ => Interlocked.Increment(ref count);

        var reports = new List<SendProgress>();
        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);
        await sender.SendAsync(ReceiverPeer, sources, new Progress<SendProgress>(p => { lock (reports) reports.Add(p); }));

        // Progress is reported asynchronously; give the last callbacks a moment to land.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref count) < 3 && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.Equal(3, Volatile.Read(ref count));
        Assert.Equal(3, Directory.GetFiles(_downloadFolder, "*", SearchOption.AllDirectories).Length);

        foreach (var s in sources) File.Delete(s);
    }

    [Fact]
    public async Task Rejected_transfer_surfaces_as_an_exception()
    {
        _receiver.ApproveTransfer = (_, _) => Task.FromResult(false);
        var source = WriteTempFile([1, 2, 3], $"dropzone-rejected-{Guid.NewGuid():N}.bin");

        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);

        var ex = await Assert.ThrowsAsync<SendRejectedException>(
            () => sender.SendAsync(ReceiverPeer, [source]));

        Assert.Contains("declined", ex.Message);
        File.Delete(source);
    }

    [Fact]
    public async Task Remote_filename_cannot_escape_the_download_folder()
    {
        // The sender uses the local file name, so drive the endpoint directly with a hostile name.
        var certificate = SelfSignedCertificate.Create();
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var http = new HttpClient(handler);

        var prepare = new PrepareUploadRequest
        {
            Info = SenderInfo(),
            Files = new Dictionary<string, FileDto>
            {
                ["0"] = new() { Id = "0", FileName = @"..\..\escaped.txt", Size = 3, FileType = "text/plain" }
            }
        };

        var prepared = await http.PostAsJsonAsync(
            $"https://127.0.0.1:{Port}{LocalSendProtocol.PrepareUploadPath}", prepare, LocalSendJson.Options);
        prepared.EnsureSuccessStatusCode();

        var session = await prepared.Content.ReadFromJsonAsync<PrepareUploadResponse>(LocalSendJson.Options);

        var url = $"https://127.0.0.1:{Port}{LocalSendProtocol.UploadPath}" +
                  $"?sessionId={session!.SessionId}&fileId=0&token={session.Files["0"]}";

        var upload = await http.PostAsync(url, new ByteArrayContent([1, 2, 3]));
        upload.EnsureSuccessStatusCode();

        var landed = Directory.GetFiles(_downloadFolder, "*", SearchOption.AllDirectories);
        Assert.Single(landed);
        Assert.Equal("escaped.txt", Path.GetFileName(landed[0]));
        Assert.StartsWith(_downloadFolder, Path.GetFullPath(landed[0]));
    }

    [Fact]
    public async Task Completed_transfer_fires_once_with_every_file_and_the_sender()
    {
        var sources = Enumerable.Range(0, 3)
            .Select(i => WriteTempFile(RandomNumberGenerator.GetBytes(1024), $"dropzone-grp-{i}-{Guid.NewGuid():N}.bin"))
            .ToList();

        var completed = new TaskCompletionSource<CompletedTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fireCount = 0;
        _receiver.TransferCompleted += t => { Interlocked.Increment(ref fireCount); completed.TrySetResult(t); };

        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);
        await sender.SendAsync(ReceiverPeer, sources);

        var transfer = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(3, transfer.Files.Count);
        Assert.Equal("test-sender", transfer.Sender.Alias);
        Assert.Equal("desktop", transfer.Sender.DeviceType);
        Assert.True(Directory.Exists(transfer.Folder));

        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref fireCount));

        foreach (var s in sources) File.Delete(s);
    }

    [Fact]
    public async Task The_start_of_a_transfer_is_told_and_its_end_even_when_nothing_arrived()
    {
        var told = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _receiver.TransferStarted += s => told.Enqueue($"start {s.SessionId}");
        _receiver.TransferCompleted += t => told.Enqueue($"end {t.SessionId} {t.Files.Count} {t.Interrupted}");
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var http = new HttpClient(handler);

        using var prepared = await http.PostAsJsonAsync($"{ReceiverPeer.BaseUrl}{LocalSendProtocol.PrepareUploadPath}",
            new PrepareUploadRequest
            {
                Info = SenderInfo(), Files = new() { ["0"] = new FileDto { Id = "0", FileName = "a.bin", Size = 1 } }
            }, LocalSendJson.Options);
        var session = (await prepared.Content.ReadFromJsonAsync<PrepareUploadResponse>(LocalSendJson.Options))!.SessionId;
        Assert.Equal([$"start {session}"], told);

        using var cancelled = await http.PostAsync(
            $"{ReceiverPeer.BaseUrl}{LocalSendProtocol.CancelPath}?sessionId={session}", null);
        Assert.Equal([$"start {session}", $"end {session} 0 True"], told);
    }

    [Fact]
    public async Task A_text_message_arrives_without_leaving_a_file()
    {
        var text = new TaskCompletionSource<ReceivedText>(TaskCreationOptions.RunContinuationsAsynchronously);
        _receiver.TextReceived += t => text.TrySetResult(t);

        await new LocalSendSender(SenderInfo(), SenderIdentity).SendTextAsync(ReceiverPeer, "run backup");

        var message = await text.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("run backup", message.Text);
        Assert.Equal("test-sender", message.Sender.Alias);
        Assert.True(message.SenderVerified);
        Assert.Empty(Directory.GetFileSystemEntries(_downloadFolder));
    }

    [Fact]
    public async Task A_text_file_is_a_file_and_not_a_message()
    {
        var source = WriteTempFile("run backup"u8.ToArray(), $"dropzone-msg-{Guid.NewGuid():N}.txt");
        var messages = 0;
        _receiver.TextReceived += _ => Interlocked.Increment(ref messages);

        await new LocalSendSender(SenderInfo(), SenderIdentity).SendAsync(ReceiverPeer, [source]);

        Assert.Equal(0, messages);
        Assert.Single(Directory.GetFiles(_downloadFolder, "*", SearchOption.AllDirectories));
        File.Delete(source);
    }

    [Fact]
    public async Task A_sender_cannot_claim_a_fingerprint_that_is_not_its_own()
    {
        var info = SenderInfo();
        info.Fingerprint = "someone-else";

        await Assert.ThrowsAsync<SendRejectedException>(
            () => new LocalSendSender(info, SenderIdentity).SendTextAsync(ReceiverPeer, "run backup"));
    }

    [Fact]
    public async Task Nothing_is_sent_to_a_device_with_another_certificate()
    {
        var impostor = ReceiverPeer with { Fingerprint = "expected-another-device" };

        await Assert.ThrowsAsync<HttpRequestException>(
            () => new LocalSendSender(SenderInfo(), SenderIdentity).SendTextAsync(impostor, "secret"));
    }

    [Fact]
    public async Task A_folder_keeps_its_structure()
    {
        var album = Path.Combine(Directory.CreateTempSubdirectory("dropzone-src-").FullName, "Album");
        Directory.CreateDirectory(Path.Combine(album, "2025"));
        File.WriteAllText(Path.Combine(album, "top.bin"), "1");
        File.WriteAllText(Path.Combine(album, "2025", "inner.bin"), "22");

        await new LocalSendSender(SenderInfo(), SenderIdentity).SendAsync(ReceiverPeer, [album]);

        var transfer = Assert.Single(Directory.GetDirectories(_downloadFolder));
        Assert.Equal("1", File.ReadAllText(Path.Combine(transfer, "Album", "top.bin")));
        Assert.Equal("22", File.ReadAllText(Path.Combine(transfer, "Album", "2025", "inner.bin")));
    }

    [Fact]
    public async Task Pin_is_asked_for_checked_and_locks_out_after_three_wrong_ones()
    {
        _receiver.Pin = () => "4711";
        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);

        await Assert.ThrowsAsync<PinRequiredException>(() => sender.SendTextAsync(ReceiverPeer, "x"));
        await sender.SendTextAsync(ReceiverPeer, "x", pin: "4711");

        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<PinRequiredException>(() => sender.SendTextAsync(ReceiverPeer, "x", pin: "0000"));

        var locked = await Assert.ThrowsAsync<SendRejectedException>(
            () => sender.SendTextAsync(ReceiverPeer, "x", pin: "4711"));
        Assert.Contains("locked", locked.Message);
    }

    [Fact]
    public async Task Cancelling_frees_the_receiver_and_leaves_no_partial_file()
    {
        var source = WriteTempFile(new byte[64 * 1024 * 1024], $"dropzone-cancel-{Guid.NewGuid():N}.bin");
        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sender.SendAsync(ReceiverPeer, [source], new CancelOnFirstReport(cts), cts.Token));

        var small = WriteTempFile([1], $"dropzone-after-{Guid.NewGuid():N}.bin");
        await sender.SendAsync(ReceiverPeer, [small]);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        string[] landed;
        do
        {
            landed = Directory.GetFiles(_downloadFolder, "*", SearchOption.AllDirectories);
            if (landed.Length > 1) await Task.Delay(50);
        } while (landed.Length > 1 && DateTime.UtcNow < deadline);

        Assert.Equal(Path.GetFileName(small), Path.GetFileName(Assert.Single(landed)));
        File.Delete(source);
        File.Delete(small);
    }

    sealed class CancelOnFirstReport(CancellationTokenSource cts) : IProgress<SendProgress>
    {
        public void Report(SendProgress value) => cts.Cancel();
    }

    [Fact]
    public async Task A_probe_finds_the_device_and_introduces_us()
    {
        var registered = new TaskCompletionSource<Peer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _receiver.PeerRegistered += p => registered.TrySetResult(p);

        var found = await new PeerProbe(SenderInfo(), SenderIdentity).AskAsync(IPAddress.Loopback, Port);

        Assert.Equal(ReceiverPeer, found);
        var peer = await registered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("test-sender", peer.Alias);
        Assert.Equal(53319, peer.Port);
    }

    [Fact]
    public async Task Each_transfer_lands_in_its_own_folder()
    {
        var a = WriteTempFile([1, 2, 3], $"dropzone-f1-{Guid.NewGuid():N}.bin");
        var b = WriteTempFile([4, 5, 6], $"dropzone-f2-{Guid.NewGuid():N}.bin");

        var sender = new LocalSendSender(SenderInfo(), SenderIdentity);
        await sender.SendAsync(ReceiverPeer, [a]);
        await Task.Delay(1100); // folder name is second-resolution
        await sender.SendAsync(ReceiverPeer, [b]);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Directory.GetDirectories(_downloadFolder).Length < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.Equal(2, Directory.GetDirectories(_downloadFolder).Length);
        File.Delete(a);
        File.Delete(b);
    }

    [Fact]
    public async Task Upload_with_a_bad_token_is_refused()
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var http = new HttpClient(handler);

        var url = $"https://127.0.0.1:{Port}{LocalSendProtocol.UploadPath}?sessionId=x&fileId=0&token=wrong";
        var response = await http.PostAsync(url, new ByteArrayContent([1]));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Register_returns_our_device_info()
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var http = new HttpClient(handler);

        var response = await http.PostAsync($"https://127.0.0.1:{Port}{LocalSendProtocol.RegisterPath}", null);
        response.EnsureSuccessStatusCode();

        var info = await response.Content.ReadFromJsonAsync<DeviceInfo>(LocalSendJson.Options);

        Assert.Equal("test-receiver", info!.Alias);
        Assert.Equal(_receiverInfo.Fingerprint, info.Fingerprint);
        Assert.Equal("2.0", info.Version);
    }
}
