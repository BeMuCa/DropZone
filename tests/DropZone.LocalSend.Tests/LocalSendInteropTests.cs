using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace DropZone.LocalSend.Tests;

/// <summary>Runs only where LOCALSEND_CLI points at the official LocalSend CLI, as it does in CI.</summary>
sealed class InteropFactAttribute : FactAttribute
{
    public static readonly string? Cli = Environment.GetEnvironmentVariable("LOCALSEND_CLI");

    public InteropFactAttribute()
    {
        if (string.IsNullOrEmpty(Cli)) Skip = "Set LOCALSEND_CLI to the official LocalSend CLI to run this.";
    }
}

/// <summary>
/// DropZone against the real thing. DropZone against DropZone cannot notice when both ends share a
/// misunderstanding, which is how sending to LocalSend stayed broken.
/// </summary>
public sealed class LocalSendInteropTests : IAsyncLifetime
{
    readonly string _root = Directory.CreateTempSubdirectory("dropzone-interop-").FullName;
    readonly X509Certificate2 _identity = SelfSignedCertificate.Create("interop");
    readonly int _cliPort = FreePort();
    readonly int _ourPort = FreePort();
    readonly List<Process> _started = [];
    LocalSendReceiver _receiver = null!;

    string Downloads => Path.Combine(_root, "cli-downloads");
    string OurDownloads => Path.Combine(_root, "our-downloads");

    static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    DeviceInfo Self => new()
    {
        Alias = "dropzone-interop",
        DeviceType = "desktop",
        Fingerprint = SelfSignedCertificate.FingerprintOf(_identity),
        Port = _ourPort,
        Protocol = "https"
    };

    public async Task InitializeAsync()
    {
        if (InteropFactAttribute.Cli is null) return;

        Directory.CreateDirectory(Downloads);

        // Paired devices are accepted without a key press, and their address is known up front.
        var config = Path.Combine(_root, "config", "localsend-cli");
        Directory.CreateDirectory(config);
        await File.WriteAllTextAsync(Path.Combine(config, "paired-v2.json"), JsonSerializer.Serialize(new
        {
            version = 1,
            devices = new Dictionary<string, object>
            {
                [Self.Fingerprint.ToUpperInvariant()] = new
                {
                    alias = Self.Alias,
                    channels = new[] { new { host = "127.0.0.1", port = _ourPort, protocol = "HTTPS" } }
                }
            }
        }));

        _receiver = new LocalSendReceiver(Self, _identity) { DownloadFolder = () => OurDownloads };
        await _receiver.StartAsync(_ourPort);
    }

    public async Task DisposeAsync()
    {
        foreach (var process in _started)
        {
            if (!process.HasExited) process.Kill();
            process.Dispose();
        }

        if (_receiver is not null) await _receiver.DisposeAsync();
    }

    Process Cli(params string[] arguments)
    {
        // Its own hidden console: the CLI reads keys and refuses to run without one.
        var info = new ProcessStartInfo(InteropFactAttribute.Cli!, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root
        };
        info.Environment["XDG_CONFIG_HOME"] = Path.Combine(_root, "config");

        var process = Process.Start(info)!;
        _started.Add(process);
        return process;
    }

    async Task<Peer> StartCliAsync()
    {
        var cli = Cli("--alias", "real-localsend", "--port", _cliPort.ToString(), "--destination", Downloads);

        var probe = new PeerProbe(Self, _identity);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (cli.HasExited) throw new InvalidOperationException($"The LocalSend CLI quit with {cli.ExitCode}.");
            if (await probe.AskAsync(IPAddress.Loopback, _cliPort) is { } peer) return peer;
            await Task.Delay(250);
        }

        throw new TimeoutException("The LocalSend CLI never answered.");
    }

    [InteropFact]
    public async Task LocalSend_accepts_files_and_folders_from_us()
    {
        var peer = await StartCliAsync();
        Assert.Equal("real-localsend", peer.Alias);

        var album = Path.Combine(_root, "Album");
        Directory.CreateDirectory(Path.Combine(album, "2025"));
        await File.WriteAllTextAsync(Path.Combine(album, "2025", "inner.bin"), "inside");
        var single = Path.Combine(_root, "single.bin");
        await File.WriteAllTextAsync(single, "alone");

        await new LocalSendSender(Self, _identity).SendAsync(peer, [album, single]);

        Assert.Equal("inside", await ReadWhenThereAsync("inner.bin"));
        Assert.Equal("alone", await ReadWhenThereAsync("single.bin"));
    }

    [InteropFact]
    public async Task LocalSend_reaches_us_with_a_message()
    {
        var text = new TaskCompletionSource<ReceivedText>(TaskCreationOptions.RunContinuationsAsynchronously);
        _receiver.TextReceived += t => text.TrySetResult(t);

        // The CLI looks for its target once, for 500 ms, and quits when a busy machine is slower.
        var exitCodes = new List<int>();
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (!text.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            var cli = Cli("--alias", "real-localsend", "--port", _cliPort.ToString(),
                "send", "--to", Self.Alias, "--text", "Timer 5");
            await Task.WhenAny(text.Task, cli.WaitForExitAsync(), Task.Delay(deadline - DateTime.UtcNow));
            if (cli.HasExited) exitCodes.Add(cli.ExitCode);
        }

        Assert.True(text.Task.IsCompleted, $"No message arrived. CLI exit codes: {string.Join(", ", exitCodes)}");
        var message = await text.Task;

        Assert.Equal("Timer 5", message.Text);
        Assert.Equal("real-localsend", message.Sender.Alias);
        Assert.True(message.SenderVerified);
    }

    async Task<string> ReadWhenThereAsync(string name)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var path = Directory.EnumerateFiles(Downloads, name, SearchOption.AllDirectories).FirstOrDefault();
            try
            {
                if (path is not null) return await File.ReadAllTextAsync(path);
            }
            catch (IOException)
            {
                // Still being written.
            }

            await Task.Delay(100);
        }

        throw new FileNotFoundException($"{name} never arrived.");
    }
}
