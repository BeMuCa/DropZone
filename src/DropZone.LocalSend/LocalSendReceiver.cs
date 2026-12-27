using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DropZone.LocalSend;

public sealed record ReceivedFile(
    FileDto File, string SavedPath, string SessionId, DeviceInfo Sender, bool SenderVerified);

/// <summary>A transfer that is over. An interrupted one holds what arrived before, which may be nothing.</summary>
public sealed record CompletedTransfer(
    string SessionId, DeviceInfo Sender, IReadOnlyList<ReceivedFile> Files, string Folder, bool SenderVerified,
    bool Interrupted = false);

/// <summary>
/// A text message sent from a peer. LocalSend carries it in the preview of a single text file.
/// The address is carried so a reply can be sent without depending on discovery having
/// already seen that device. <paramref name="SenderVerified"/> means the sender's fingerprint was
/// proven by its certificate rather than merely claimed.
/// </summary>
public sealed record ReceivedText(string Text, DeviceInfo Sender, string RemoteAddress, bool SenderVerified);

/// <summary>
/// The receiving half of the protocol: a Kestrel host exposing the four v2 endpoints.
/// </summary>
public sealed class LocalSendReceiver : IAsyncDisposable
{
    const int MaxPinAttempts = 3;

    readonly DeviceInfo _self;
    readonly X509Certificate2 _certificate;
    readonly SessionStore _sessions = new();
    readonly Lock _bufferGate = new();
    readonly Dictionary<string, (ReceiveSession Session, List<ReceivedFile> Files)> _bySession = [];
    readonly ConcurrentDictionary<string, int> _wrongPins = new();
    int _deciding;
    WebApplication? _app;

    /// <summary>Root for incoming files. Each transfer lands in its own dated subfolder.</summary>
    public Func<string> DownloadFolder { get; set; } = () =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>
    /// Return false to reject an incoming transfer (403). Defaults to accepting. The token fires when
    /// the sender gives up waiting for the answer.
    /// </summary>
    public Func<PrepareUploadRequest, CancellationToken, Task<bool>> ApproveTransfer { get; set; } =
        (_, _) => Task.FromResult(true);

    /// <summary>The PIN a sender has to supply. Null or empty asks for none.</summary>
    public Func<string?> Pin { get; set; } = () => null;

    public event Action<ReceivedFile>? FileReceived;

    /// <summary>A transfer was let in and starts arriving. TransferCompleted follows, at the latest when the next one starts.</summary>
    public event Action<ReceiveSession>? TransferStarted;

    public event Action<CompletedTransfer>? TransferCompleted;
    public event Action<ReceivedText>? TextReceived;
    public event Action<PrepareUploadRequest>? TransferRequested;

    /// <summary>A device introduced itself, which is how LocalSend answers our announcement.</summary>
    public event Action<Peer>? PeerRegistered;

    public LocalSendReceiver(DeviceInfo self, X509Certificate2 certificate)
    {
        _self = self;
        _certificate = certificate;
    }

    public async Task StartAsync(int port = LocalSendProtocol.DefaultPort)
    {
        // CreateSlimBuilder with an explicit local content root: the default builder points the
        // content root at the app's base directory and watches it for config changes, which hangs
        // when that directory is a UNC path onto the WSL share.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "DropZone",
            ContentRootPath = Path.GetTempPath()
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(port, o => o.UseHttps(https =>
            {
                https.ServerCertificate = _certificate;

                // Optional, because older apps send none. When there is one it proves the fingerprint.
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                https.AllowAnyClientCertificate();
            }));
            k.Limits.MaxRequestBodySize = null; // videos are large
        });

        var app = builder.Build();

        app.MapPost(LocalSendProtocol.RegisterPath, async (HttpContext ctx) =>
        {
            if (await ReadAsync<DeviceInfo>(ctx) is { } info && !IsImpersonating(ctx, info) &&
                Unmapped(ctx.Connection.RemoteIpAddress) is { } address)
            {
                PeerRegistered?.Invoke(new Peer(
                    info.Alias, info.Fingerprint, address,
                    info.Port ?? LocalSendProtocol.DefaultPort, info.Protocol ?? "https"));
            }

            return Results.Json(Response(), LocalSendJson.Options);
        });

        app.MapPost(LocalSendProtocol.PrepareUploadPath, async (HttpContext ctx) =>
        {
            if (CheckPin(ctx) is { } refused) return refused;

            var request = await ReadAsync<PrepareUploadRequest>(ctx);

            if (request is null || request.Files.Count == 0)
                return Results.BadRequest();

            if (IsImpersonating(ctx, request.Info))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var verified = ctx.Connection.ClientCertificate is not null;

            if (MessageIn(request) is { } text)
            {
                TextReceived?.Invoke(new ReceivedText(text.Trim(), request.Info, RemoteAddress(ctx), verified));
                return Results.NoContent();
            }

            TransferRequested?.Invoke(request);

            // Someone is already being asked about another transfer.
            if (Interlocked.Exchange(ref _deciding, 1) == 1)
                return Results.StatusCode(StatusCodes.Status409Conflict);

            try
            {
                if (!await ApproveTransfer(request, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            finally
            {
                Interlocked.Exchange(ref _deciding, 0);
            }

            try
            {
                var session = _sessions.Create(request.Files, RemoteAddress(ctx), request.Info, verified);
                FinishInterrupted();
                lock (_bufferGate) _bySession[session.SessionId] = (session, []);
                TransferStarted?.Invoke(session);

                return Results.Json(
                    new PrepareUploadResponse
                    {
                        SessionId = session.SessionId,
                        Files = session.FileTokens.ToDictionary(p => p.Key, p => p.Value)
                    },
                    LocalSendJson.Options);
            }
            catch (SessionBusyException)
            {
                return Results.StatusCode(StatusCodes.Status409Conflict);
            }
        });

        app.MapPost(LocalSendProtocol.UploadPath, async (HttpContext ctx) =>
        {
            var sessionId = ctx.Request.Query["sessionId"].ToString();
            var fileId = ctx.Request.Query["fileId"].ToString();
            var token = ctx.Request.Query["token"].ToString();

            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(token))
                return Results.BadRequest();

            if (!_sessions.TryValidate(sessionId, fileId, token, RemoteAddress(ctx), out var file))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var session = _sessions.Active;
            var sender = session?.Sender ?? new DeviceInfo { Alias = "Unknown" };
            var folder = FolderForSession(sessionId, sender);

            var target = SafeFileName.Deduplicate(SafeFileName.ResolveInside(folder, file!.FileName));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var succeeded = false;
            _sessions.UploadStarted(sessionId);
            try
            {
                await using (var output = File.Create(target))
                    await ctx.Request.Body.CopyToAsync(output, ctx.RequestAborted);
                succeeded = true;
            }
            finally
            {
                if (!succeeded) File.Delete(target);
                _sessions.UploadEnded(sessionId, succeeded);
            }

            var received = new ReceivedFile(file, target, sessionId, sender, session?.SenderVerified ?? false);
            FileReceived?.Invoke(received);

            lock (_bufferGate)
            {
                if (_bySession.TryGetValue(sessionId, out var open)) open.Files.Add(received);
            }

            if (_sessions.MarkReceived(sessionId, fileId) is { } finished)
            {
                List<ReceivedFile> files;
                lock (_bufferGate)
                {
                    _bySession.Remove(sessionId, out var buffered);
                    files = buffered.Files ?? [];
                }

                TransferCompleted?.Invoke(new CompletedTransfer(
                    sessionId, finished.Sender, files, folder, finished.SenderVerified));
            }

            return Results.Ok();
        });

        app.MapPost(LocalSendProtocol.CancelPath, (HttpContext ctx) =>
        {
            var id = ctx.Request.Query["sessionId"].ToString();
            _sessions.Cancel(id);
            FinishInterrupted(id);
            return Results.Ok();
        });

        _app = app;
        await app.StartAsync();
    }

    readonly Dictionary<string, string> _sessionFolders = [];

    string FolderForSession(string sessionId, DeviceInfo sender)
    {
        lock (_bufferGate)
        {
            if (_sessionFolders.TryGetValue(sessionId, out var existing)) return existing;

            var stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
            var who = SafeFileName.Of(string.IsNullOrWhiteSpace(sender.Alias) ? "Unknown" : sender.Alias);
            var folder = Path.Combine(DownloadFolder(), $"{stamp} {who}");
            _sessionFolders[sessionId] = folder;
            return folder;
        }
    }

    /// <summary>
    /// Files that arrived before a transfer broke off are on disk, so they still belong in the
    /// history. Without an id, every session still open is finished: a new one just replaced it.
    /// </summary>
    void FinishInterrupted(string? sessionId = null)
    {
        List<(ReceiveSession Session, List<ReceivedFile> Files)> interrupted;
        lock (_bufferGate)
        {
            var ids = _bySession.Keys.Where(id => sessionId is null || id == sessionId).ToList();
            interrupted = ids.Select(id => _bySession[id]).ToList();
            foreach (var id in ids) _bySession.Remove(id);
        }

        foreach (var (session, files) in interrupted)
            TransferCompleted?.Invoke(new CompletedTransfer(
                session.SessionId, session.Sender, files, FolderForSession(session.SessionId, session.Sender),
                session.SenderVerified, Interrupted: true));
    }

    static async Task<T?> ReadAsync<T>(HttpContext ctx) where T : class
    {
        try
        {
            return await ctx.Request.ReadFromJsonAsync<T>(LocalSendJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>A single small text file that brings its content along as preview is a message.</summary>
    static string? MessageIn(PrepareUploadRequest request)
    {
        if (request.Files.Count != 1) return null;

        var file = request.Files.Values.First();
        var isText = file.FileType?.StartsWith("text", StringComparison.OrdinalIgnoreCase) ?? false;

        return isText && file.Preview is { } preview &&
               file.Size <= LocalSendProtocol.MaxMessageBytes &&
               Encoding.UTF8.GetByteCount(preview) <= LocalSendProtocol.MaxMessageBytes
            ? preview
            : null;
    }

    /// <summary>True when the sender's certificate contradicts the fingerprint it claims.</summary>
    static bool IsImpersonating(HttpContext ctx, DeviceInfo claimed) =>
        ctx.Connection.ClientCertificate is { } certificate &&
        !SelfSignedCertificate.FingerprintOf(certificate)
            .Equals(claimed.Fingerprint, StringComparison.OrdinalIgnoreCase);

    IResult? CheckPin(HttpContext ctx)
    {
        var expected = Pin();
        if (string.IsNullOrEmpty(expected)) return null;

        var address = RemoteAddress(ctx);
        if (_wrongPins.GetValueOrDefault(address) >= MaxPinAttempts)
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);

        var given = ctx.Request.Query["pin"].ToString();
        if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
        {
            _wrongPins.TryRemove(address, out _);
            return null;
        }

        // Asking without a PIN is how a sender finds out that one is needed.
        if (given.Length > 0) _wrongPins.AddOrUpdate(address, 1, (_, count) => count + 1);

        return Results.StatusCode(StatusCodes.Status401Unauthorized);
    }

    DeviceInfo Response() => new()
    {
        Alias = _self.Alias,
        Version = _self.Version,
        DeviceModel = _self.DeviceModel,
        DeviceType = _self.DeviceType,
        Fingerprint = _self.Fingerprint,
        Download = _self.Download
    };

    static string RemoteAddress(HttpContext ctx) => Unmapped(ctx.Connection.RemoteIpAddress)?.ToString() ?? "";

    /// <summary>We listen on both IP versions at once, where 10.0.0.5 shows up as ::ffff:10.0.0.5.</summary>
    static IPAddress? Unmapped(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }
}
