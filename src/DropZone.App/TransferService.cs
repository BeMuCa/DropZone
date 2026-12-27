using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using DropZone.Core;
using DropZone.LocalSend;
using DropZone.Mtp;

namespace DropZone.App;

public sealed record ScriptInvocation(string ScriptName, string Sender, bool Allowed, string Detail);

/// <summary>
/// Owns the long-lived pieces — certificate, receiver, discovery, phone source, history,
/// scripts — and gives the UI one surface to talk to.
/// </summary>
public sealed class TransferService : IAsyncDisposable
{
    readonly X509Certificate2 _certificate;
    readonly DeviceInfo _self;
    readonly PeerProbe _probe;
    readonly IPhoneSource _phone;

    LocalSendReceiver? _receiver;
    PeerDiscovery? _discovery;
    ShortcutServer? _shortcuts;

    readonly ReceivedFiler _filer;
    readonly PendingReplies _replies = new();

    public Settings Settings { get; }
    public TransferHistory History { get; }
    public ScriptRegistry Scripts { get; }

    public bool IsReceiving => _receiver is not null;

    /// <summary>Where Shortcuts requests are answered, or null while that is off.</summary>
    public int? ShortcutPort => _shortcuts?.Port;

    public IReadOnlyList<Peer> Peers => _discovery?.Peers.ToList() ?? [];

    public event Action? PeersChanged;
    public event Action? HistoryChanged;
    public event Action<ScriptInvocation>? ScriptInvoked;

    public TransferService(Settings settings, IPhoneSource? phone = null)
    {
        Settings = settings;
        _phone = phone ?? new MediaDevicesPhoneSource();
        Thumbnails = new ThumbnailLoader(_phone, () => Phone.IsBusy);
        AutoImport = new AutoImporter(_phone, settings, Phone);
        settings.EnsureFolders();
        ExampleScripts.SeedIfEmpty(settings.ScriptsFolder);

        // Write settings back on every start so the file always shows the current defaults —
        // otherwise the interpreter map is invisible until someone edits one in the UI.
        settings.Save();

        History = new TransferHistory(settings.HistoryPath);
        _filer = new ReceivedFiler(settings, History);
        Scripts = new ScriptRegistry(settings.ScriptsFolder, settings.ScriptConfigPath, settings.Interpreters);

        _certificate = SelfSignedCertificate.LoadOrCreate(Settings.IdentityPath);

        _self = DeviceInfo.Desktop(settings.Alias, _certificate);

        _probe = new PeerProbe(_self, _certificate);
    }

    /// <summary>
    /// Puts a yes/no question to the person at this PC. Null while there is nobody to ask, which
    /// counts as no.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? AskPerson { get; set; }

    /// <summary>Puts a text into this PC's clipboard and tells the person there if that fails.</summary>
    public Action<string>? ToClipboard { get; set; }

    /// <summary>Set when something started but degraded — shown in the UI rather than thrown.</summary>
    public string? StartupWarning { get; private set; }

    /// <summary>Interfaces discovery actually joined on — empty means nobody can find us.</summary>
    public IReadOnlyList<System.Net.IPAddress> ListeningOn => _discovery?.JoinedInterfaces ?? [];

    public async Task StartAsync()
    {
        _discovery = new PeerDiscovery(_self, _probe);
        _discovery.PeerFound += _ => PeersChanged?.Invoke();
        _discovery.Start();

        if (!_discovery.CanListen)
            StartupWarning = "Another app owns the discovery port — devices will not appear automatically.";

        if (Settings.ReceiveOnStart)
        {
            try
            {
                await SetReceivingAsync(true);
            }
            catch (InvalidOperationException ex)
            {
                StartupWarning = ex.Message;
            }
        }

        if (Settings.ShortcutsEnabled)
        {
            try
            {
                await SetShortcutsAsync(true);
            }
            catch (InvalidOperationException ex)
            {
                StartupWarning = StartupWarning is null ? ex.Message : $"{StartupWarning} {ex.Message}";
            }
        }

        try
        {
            await _discovery.AnnounceAsync();
        }
        catch (SocketException)
        {
            // Announcing is best effort; a blocked multicast must not stop startup.
        }
    }

    public async Task SetReceivingAsync(bool on)
    {
        if (on == IsReceiving) return;

        if (on)
        {
            var receiver = new LocalSendReceiver(_self, _certificate)
            {
                DownloadFolder = () => Settings.ReceivedFolder,
                Pin = () => Settings.Pin,
                ApproveTransfer = ApproveAsync
            };

            receiver.TransferStarted += _filer.Started;
            receiver.TransferCompleted += OnTransferCompleted;
            receiver.TextReceived += OnTextReceived;
            receiver.PeerRegistered += peer => _discovery?.Observe(peer);

            try
            {
                await receiver.StartAsync(LocalSendProtocol.DefaultPort);
            }
            catch (IOException ex)
            {
                // Almost always "address already in use" — another DropZone or the real
                // LocalSend app owns the port. Stay alive with receiving off.
                await receiver.DisposeAsync();
                throw new InvalidOperationException(
                    $"Port {LocalSendProtocol.DefaultPort} is already in use — is LocalSend or another " +
                    $"DropZone running? ({ex.InnerException?.Message ?? ex.Message})");
            }

            _receiver = receiver;

            if (_discovery is not null)
                await _discovery.AnnounceAsync();
        }
        else
        {
            var receiver = _receiver;
            _receiver = null;
            if (receiver is not null) await receiver.DisposeAsync();
            _filer.ReceiverStopped();
        }
    }

    public async Task SetShortcutsAsync(bool on)
    {
        if (on == _shortcuts is not null) return;

        if (on)
        {
            if (Settings.ShortcutToken.Length == 0)
            {
                Settings.RenewShortcutToken();
                Settings.Save();
            }

            var server = new ShortcutServer(Settings, _filer, Scripts);
            server.Filed += () => HistoryChanged?.Invoke();
            server.ScriptInvoked += invocation => ScriptInvoked?.Invoke(invocation);

            try
            {
                await server.StartAsync(Settings.ShortcutPort);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ArgumentOutOfRangeException)
            {
                await server.DisposeAsync();
                throw new InvalidOperationException(
                    $"Shortcuts cannot use port {Settings.ShortcutPort} ({ex.InnerException?.Message ?? ex.Message}). " +
                    "Change ShortcutPort in settings.json if another program needs it.");
            }

            _shortcuts = server;
        }
        else
        {
            var server = _shortcuts;
            _shortcuts = null;
            if (server is not null) await server.DisposeAsync();
        }
    }

    Task<bool> ApproveAsync(PrepareUploadRequest request, CancellationToken cancellationToken)
    {
        if (Settings.AutoAccept) return Task.FromResult(true);

        var size = Human.Bytes(request.Files.Values.Sum(f => f.Size));
        var names = string.Join("\n", request.Files.Values.Take(5).Select(f => f.FileName));
        var more = request.Files.Count > 5 ? $"\n+ {request.Files.Count - 5} more" : "";

        return AskAsync(
            $"{request.Info.Alias} wants to send {request.Files.Count} file(s), {size}:\n\n{names}{more}",
            cancellationToken);
    }

    Task<bool> AskAsync(string question, CancellationToken cancellationToken) =>
        AskPerson?.Invoke(question, cancellationToken) ?? Task.FromResult(false);

    internal void OnTransferCompleted(CompletedTransfer transfer)
    {
        _filer.Take(transfer);
        HistoryChanged?.Invoke();
    }

    async void OnTextReceived(ReceivedText message)
    {
        try
        {
            await HandleTextAsync(message);
        }
        catch (Exception ex)
        {
            ScriptInvoked?.Invoke(new ScriptInvocation(message.Text, message.Sender.Alias, false, ex.Message));
        }
    }

    internal async Task HandleTextAsync(ReceivedText message)
    {
        // An answer to something we asked that device, not an instruction for us.
        if (_replies.TryAnswer(message.RemoteAddress, message.Text)) return;

        if (FolderCommand.TryParse(message.Text, out var folder) && (IsPaired(message) || await PairAsync(message)))
        {
            // Also into the history: "folder structure looks good" is a message that only looks like a command.
            AddToHistory(message);
            _ = ReplyAsync(message, $"DropZone: {_filer.FileFor(message.Sender.Fingerprint, folder)}.");
            HistoryChanged?.Invoke();
            return;
        }

        var decision = ScriptGate.Evaluate(message.Text, Settings.AllowRemoteScripts, Scripts, IsPaired(message));

        if (decision.Outcome == ScriptGateOutcome.NotACommand)
        {
            AddToHistory(message);
            HistoryChanged?.Invoke();

            // What another DropZone answers to a command is news, not something to paste.
            if (Settings.ReceivedTextToClipboard && IsPaired(message) &&
                !message.Text.StartsWith("DropZone: ") && !message.Text.StartsWith(ScriptGate.HelpReplyPrefix))
                ToClipboard?.Invoke(message.Text);
            return;
        }

        if (decision.Outcome == ScriptGateOutcome.NotPaired && await PairAsync(message))
            decision = ScriptGate.Evaluate(message.Text, Settings.AllowRemoteScripts, Scripts, senderPaired: true);

        if (decision.Outcome == ScriptGateOutcome.HelpRequested)
        {
            _ = ReplyAsync(message, ScriptGate.BuildHelpReply(Settings.AllowRemoteScripts, Scripts));
            ScriptInvoked?.Invoke(new ScriptInvocation("help", message.Sender.Alias, true, "Sent command list"));
            return;
        }

        if (!decision.IsAllowed)
        {
            ScriptInvoked?.Invoke(new ScriptInvocation(
                message.Text, message.Sender.Alias, false, decision.Detail));
            _ = ReplyAsync(message, $"DropZone: {decision.Detail}. Send \"help\" to see what is available.");
            return;
        }

        var script = decision.Script!;
        try
        {
            var run = Scripts.Run(script, decision.Arguments);
            ScriptInvoked?.Invoke(new ScriptInvocation(script.DisplayName, message.Sender.Alias, true, "Started"));
            _ = ReportAsync(message, run);
        }
        catch (Exception ex)
        {
            ScriptInvoked?.Invoke(new ScriptInvocation(script.DisplayName, message.Sender.Alias, false, ex.Message));
            _ = ReplyAsync(message, $"DropZone: {script.HowToCall} failed - {ex.Message}");
        }
    }

    void AddToHistory(ReceivedText message) => History.Add(new TransferEntry
    {
        Direction = TransferDirection.Received,
        PeerAlias = message.Sender.Alias,
        PeerKind = PeerKindMapper.From(message.Sender.DeviceType),
        Text = message.Text
    });

    bool IsPaired(ReceivedText message) =>
        message.SenderVerified && Settings.IsPaired(message.Sender.Fingerprint);

    /// <summary>The first script or folder a device asks for is the moment to decide whether it may.</summary>
    async Task<bool> PairAsync(ReceivedText message)
    {
        if (!message.SenderVerified || Interlocked.Exchange(ref _pairing, 1) == 1) return false;

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            if (!await AskAsync(
                    $"{message.Sender.Alias} ({message.RemoteAddress}) sent \"{message.Text}\".\n\n" +
                    "Pair it? It can then start every script ticked for remote start and choose the folder its files go to.", limit.Token))
                return false;
        }
        finally
        {
            Interlocked.Exchange(ref _pairing, 0);
        }

        Settings.PairedDevices.Add(new PairedDevice(message.Sender.Fingerprint, message.Sender.Alias));
        Settings.Save();
        return true;
    }

    int _pairing;

    /// <summary>
    /// Tells the device that its script started, and later how it ended. A phone takes no message while
    /// it still shows the last one, which is likely after a short script, so the second is repeated.
    /// Nothing waits for this: every script reports on its own.
    /// </summary>
    async Task ReportAsync(ReceivedText message, ScriptRun run)
    {
        await ReplyAsync(message, $"DropZone: started {run.Script.HowToCall}.");
        await run.Completion;

        var report = ScriptReport.Of(run, LocalSendProtocol.MaxMessageBytes);
        var ended = Stopwatch.StartNew();
        for (var i = 0; ; i++)
        {
            var left = ReportLimit - ended.Elapsed;
            if (left <= TimeSpan.Zero || await ReplyAsync(message, report, left)) return;
            await Task.Delay(ReportPauses[Math.Min(i, ReportPauses.Length - 1)]);
        }
    }

    /// <summary>A device that takes a reply and never answers must not hold up the report that follows.</summary>
    internal TimeSpan ReplyLimit { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Long, because a phone may answer only when its owner has closed the message, this one or the one before.
    /// </summary>
    internal TimeSpan ReportLimit { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Between two tries while the phone is busy; the last one repeats.</summary>
    internal TimeSpan[] ReportPauses { get; set; } = [.. new[] { 2, 5, 10, 20, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    /// <summary>Answers the device that sent a command, using the address the request arrived on.</summary>
    /// <returns>False when the device was busy and the reply is worth repeating.</returns>
    async Task<bool> ReplyAsync(ReceivedText message, string text, TimeSpan? patience = null)
    {
        try
        {
            if (!System.Net.IPAddress.TryParse(message.RemoteAddress, out var address)) return true;

            var peer = new Peer(
                message.Sender.Alias,
                message.Sender.Fingerprint,
                address,
                message.Sender.Port ?? LocalSendProtocol.DefaultPort,
                message.Sender.Protocol ?? "https");

            using var limit = new CancellationTokenSource(patience ?? ReplyLimit);
            await new LocalSendSender(_self, _certificate).SendTextAsync(peer, text, limit.Token);
        }
        catch (PeerBusyException)
        {
            return false;
        }
        catch (Exception)
        {
            // A reply is a courtesy; failing to deliver it must not affect the command itself.
        }

        return true;
    }

    /// <summary>
    /// Announces us, which is enough on most networks. A thorough scan also asks every address
    /// around ours, for networks that do not carry multicast.
    /// </summary>
    public async Task ScanAsync(bool thorough = false, CancellationToken cancellationToken = default)
    {
        if (_discovery is null) return;

        await _discovery.AnnounceAsync();
        PeersChanged?.Invoke();

        if (!thorough) return;

        foreach (var peer in await _probe.ScanSubnetsAsync(PeerDiscovery.UsableInterfaceAddresses(), cancellationToken))
            _discovery.Observe(peer);
    }

    /// <summary>Adds a device by address. Null when no LocalSend device answers there.</summary>
    public async Task<Peer?> AddPeerAsync(System.Net.IPAddress address)
    {
        var peer = await _probe.FindAsync(address);
        if (peer is not null) _discovery?.Observe(peer, chosen: true);
        return peer;
    }

    /// <summary>Who answers at an address, without adding it to the list.</summary>
    public Task<Peer?> FindPeerAsync(System.Net.IPAddress address, int port) => _probe.FindAsync(address, port);

    public async Task<SendResult> SendAsync(
        Peer peer, IReadOnlyList<string> paths, IProgress<SendProgress>? progress,
        CancellationToken cancellationToken = default, string? pin = null)
    {
        var result = await new LocalSendSender(_self, _certificate).SendAsync(peer, paths, progress, cancellationToken, pin);

        History.Add(new TransferEntry
        {
            Direction = TransferDirection.Sent,
            PeerAlias = peer.Alias,
            PeerKind = PeerKind.Unknown,
            When = DateTime.Now,
            Folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(paths[0])),
            Files = result.Sent
                .Select(f => new TransferFile(f.Name, f.Path, f.Size)).ToList()
        });

        HistoryChanged?.Invoke();
        return result;
    }

    /// <summary>Sends a plain text message — this is how a script is triggered on another device.</summary>
    public async Task SendTextAsync(
        Peer peer, string text, string? pin = null, CancellationToken cancellationToken = default)
    {
        await new LocalSendSender(_self, _certificate).SendTextAsync(peer, text, cancellationToken, pin);

        History.Add(new TransferEntry
        {
            Direction = TransferDirection.Sent,
            PeerAlias = peer.Alias,
            Text = text
        });

        HistoryChanged?.Invoke();
    }

    /// <summary>Makes a device the one the clipboard is sent to.</summary>
    public void RememberRecipient(Peer peer)
    {
        var recipient = new LastRecipient(peer.Fingerprint, peer.Alias, peer.Protocol);
        if (recipient == Settings.SendClipboardTo) return;

        Settings.SendClipboardTo = recipient;
        Settings.Save();
    }

    /// <summary>The device last sent to, which gets a few seconds to show up again.</summary>
    public async Task<Peer> FindLastRecipientAsync(CancellationToken cancellationToken)
    {
        if (Settings.SendClipboardTo is not { } wanted)
            throw new InvalidOperationException(
                "No device to send the clipboard to yet. Send something from the Send tab first.");

        for (var i = 0; i < 15; i++)
        {
            if (Peers.FirstOrDefault(p => IsSame(p, wanted)) is { } peer) return peer;

            if (i % 5 == 0) await ScanAsync(cancellationToken: cancellationToken);
            await Task.Delay(200, cancellationToken);
        }

        throw new InvalidOperationException(
            $"{wanted.Alias} is not visible on this network. Is LocalSend or DropZone open there?");
    }

    internal static bool IsSame(Peer peer, LastRecipient wanted) =>
        peer.Fingerprint.Equals(wanted.Fingerprint, StringComparison.OrdinalIgnoreCase) && peer.Protocol == wanted.Protocol;

    /// <returns>What the other device took, for the person who pressed the hotkey.</returns>
    public async Task<string> SendClipboardAsync(
        Peer peer, ClipboardContent content, string? pin, CancellationToken cancellationToken)
    {
        if (content.Text is { } text)
        {
            await SendTextAsync(peer, text, pin, cancellationToken);
            return "text";
        }

        if (content.Png is not { } png)
            return (await SendAsync(peer, content.Files, null, cancellationToken, pin)).ToString();

        // Only files can be sent, so the image becomes one for as long as that takes.
        var folder = Directory.CreateTempSubdirectory("DropZone-clipboard-").FullName;
        try
        {
            var path = Path.Combine(folder, $"Clipboard {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
            await File.WriteAllBytesAsync(path, png, cancellationToken);
            await SendAsync(peer, [path], null, cancellationToken, pin);
            return "image";
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It is in the temp folder; whether it was sent does not depend on it.
            }
        }
    }

    /// <summary>
    /// Asks a peer something and waits for its answer. The answer comes back as an ordinary text
    /// message on our receiver, which is why this only works while receiving is on — and why it
    /// has to happen here rather than in a second process that does not own the port.
    /// </summary>
    public async Task<string?> AskAsync(Peer peer, string text, TimeSpan timeout)
    {
        if (!IsReceiving)
            throw new InvalidOperationException(
                "Receiving is off, so the answer would never arrive. Turn receiving on first.");

        return await _replies.AskAsync(
            peer.Address.ToString(),
            limit => new LocalSendSender(_self, _certificate).SendTextAsync(peer, text, limit), timeout);
    }

    /// <summary>Taken by whoever scans or imports, so that nobody else does at the same time.</summary>
    public PhoneGate Phone { get; } = new();

    public ThumbnailLoader Thumbnails { get; }

    public AutoImporter AutoImport { get; }

    public PhoneStatus PhoneStatus() => _phone.Status();

    /// <summary>
    /// Streams results so the list fills as the phone is walked. A full library is minutes of
    /// MTP round-trips; handing back one list at the end looks like a hang.
    /// </summary>
    public Task ScanPhoneAsync(
        Action<MtpItem> onItem, IProgress<ScanProgress>? progress, CancellationToken token) =>
        Task.Run(() => _phone.Scan(onItem, progress, token), token);

    public Task<ImportResult> ImportPhoneAsync(
        IReadOnlyList<MtpItem> items, IProgress<ImportProgress>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(Settings.PhotoFolder);
        var importer = new PhoneImporter(_phone, new FileImportLedger(Settings.LedgerPath));
        return importer.ImportAsync(items, Settings.PhotoFolder, progress, token);
    }

    public async ValueTask DisposeAsync()
    {
        AutoImport.Dispose();
        _discovery?.Dispose();
        if (_receiver is not null) await _receiver.DisposeAsync();
        if (_shortcuts is not null) await _shortcuts.DisposeAsync();
        _certificate.Dispose();
    }
}
