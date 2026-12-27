using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DropZone.LocalSend;

public sealed record SendProgress(string FileName, int FileIndex, int FileCount, long BytesSent, long BytesTotal)
{
    public double Fraction => BytesTotal == 0 ? 0 : (double)BytesSent / BytesTotal;
}

public class SendRejectedException(string reason) : Exception(reason);

/// <summary>The other device wants a PIN, or did not accept the one it was given.</summary>
public sealed class PinRequiredException(bool wrongPin)
    : SendRejectedException(wrongPin ? "Wrong PIN." : "The other device asks for a PIN.");

public sealed record SentFile(string Path, string Name, long Size);

public sealed record SendResult(IReadOnlyList<SentFile> Sent, int Offered)
{
    public bool Complete => Sent.Count == Offered;

    public override string ToString() => Complete ? $"{Offered} file(s)" : $"{Sent.Count} of {Offered} file(s)";
}

/// <summary>The one refusal that is worth another try.</summary>
public sealed class PeerBusyException() : SendRejectedException("The other device is busy with another transfer.");

/// <summary>
/// The sending half: prepare-upload to negotiate a session, then one POST per file.
/// </summary>
public sealed class LocalSendSender(DeviceInfo self, X509Certificate2 identity)
{
    /// <summary>Sends files and whole folders. A folder keeps its structure on the other side.</summary>
    /// <returns>What the other device took, which may be less than it was offered.</returns>
    public async Task<SendResult> SendAsync(
        Peer peer,
        IReadOnlyList<string> paths,
        IProgress<SendProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? pin = null)
    {
        var outgoing = Expand(paths);
        if (outgoing.Count == 0) throw new SendRejectedException("There are no files to send.");

        var files = outgoing.Select((entry, i) =>
        {
            var info = new FileInfo(entry.Path);
            return new FileDto
            {
                Id = i.ToString(),
                FileName = entry.Name,
                Size = info.Length,
                FileType = MimeTypes.For(info.Name),
                Metadata = new FileMetadata { Modified = info.LastWriteTimeUtc }
            };
        }).ToDictionary(f => f.Id);

        using var http = PeerHttp.Create(identity, peer.Fingerprint, Timeout.InfiniteTimeSpan);

        var session = await PrepareAsync(http, peer, files, pin, cancellationToken);
        if (session is null) throw NothingTaken();

        var taken = files.Values.Where(f => session.Files.ContainsKey(f.Id))
            .Select(f => new SentFile(outgoing[int.Parse(f.Id)].Path, f.FileName, f.Size)).ToList();

        try
        {
            if (taken.Count == 0) throw NothingTaken();
            await UploadAsync(http, peer, session, outgoing, files, progress, cancellationToken);
        }
        catch (Exception)
        {
            // The receiver holds its only session slot for us until it hears otherwise.
            await CancelAsync(http, peer, session.SessionId);
            throw;
        }

        return new SendResult(taken, outgoing.Count);
    }

    static SendRejectedException NothingTaken() => new("The other device took nothing of it.");

    /// <summary>
    /// Sends text the way LocalSend does: the text itself travels as the file's preview, which the
    /// other device shows as a message instead of saving a .txt file.
    /// </summary>
    public async Task SendTextAsync(
        Peer peer, string text, CancellationToken cancellationToken = default, string? pin = null)
    {
        var bytes = Encoding.UTF8.GetBytes(text);

        var files = new Dictionary<string, FileDto>
        {
            ["0"] = new()
            {
                Id = "0",
                FileName = $"{Guid.NewGuid():N}.txt",
                Size = bytes.Length,
                FileType = "text/plain",
                Preview = bytes.Length <= LocalSendProtocol.MaxMessageBytes ? text : null
            }
        };

        using var http = PeerHttp.Create(identity, peer.Fingerprint, Timeout.InfiniteTimeSpan);

        // No session means the receiver took the message straight from the preview, if there was one.
        var session = await PrepareAsync(http, peer, files, pin, cancellationToken);
        if (session is null)
        {
            if (files["0"].Preview is null) throw NothingTaken();
            return;
        }

        try
        {
            if (!session.Files.TryGetValue("0", out var token)) throw NothingTaken();

            using var content = new ByteArrayContent(bytes);
            using var upload = await http.PostAsync(UploadUrl(peer, session.SessionId, "0", token), content, cancellationToken);
            upload.EnsureSuccessStatusCode();
        }
        catch (Exception)
        {
            await CancelAsync(http, peer, session.SessionId);
            throw;
        }
    }

    public static IReadOnlyList<(string Path, string Name)> Expand(IReadOnlyList<string> paths)
    {
        var entries = new List<(string, string)>();

        foreach (var path in paths)
        {
            if (!Directory.Exists(path))
            {
                entries.Add((path, Path.GetFileName(path)));
                continue;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var parent = Path.GetDirectoryName(root) ?? root;

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                entries.Add((file, Path.GetRelativePath(parent, file).Replace('\\', '/')));
        }

        return entries;
    }

    async Task<PrepareUploadResponse?> PrepareAsync(
        HttpClient http, Peer peer, Dictionary<string, FileDto> files, string? pin, CancellationToken cancellationToken)
    {
        var url = $"{peer.BaseUrl}{LocalSendProtocol.PrepareUploadPath}" +
                  (string.IsNullOrEmpty(pin) ? "" : $"?pin={Uri.EscapeDataString(pin)}");

        using var response = await http.PostAsJsonAsync(
            url, new PrepareUploadRequest { Info = self, Files = files }, LocalSendJson.Options, cancellationToken);

        switch (response.StatusCode)
        {
            case HttpStatusCode.NoContent: return null;
            case HttpStatusCode.Unauthorized: throw new PinRequiredException(wrongPin: !string.IsNullOrEmpty(pin));
            case HttpStatusCode.Forbidden: throw new SendRejectedException("The other device declined the transfer.");
            case HttpStatusCode.Conflict:
                throw new PeerBusyException();
            case HttpStatusCode.TooManyRequests:
                throw new SendRejectedException("Too many wrong PINs. The other device has locked us out.");
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<PrepareUploadResponse>(LocalSendJson.Options, cancellationToken)
               ?? throw new SendRejectedException("The other device returned no session.");
    }

    static async Task UploadAsync(
        HttpClient http, Peer peer, PrepareUploadResponse session,
        IReadOnlyList<(string Path, string Name)> outgoing, Dictionary<string, FileDto> files,
        IProgress<SendProgress>? progress, CancellationToken cancellationToken)
    {
        // Files the receiver did not accept get no token and do not count towards the total.
        var accepted = files.Values.Where(f => session.Files.ContainsKey(f.Id)).ToList();
        var totalBytes = accepted.Sum(f => f.Size);
        long sentBefore = 0;

        for (var i = 0; i < accepted.Count; i++)
        {
            var dto = accepted[i];
            var index = i + 1;
            var before = sentBefore;

            await using var stream = new ProgressStream(
                File.OpenRead(outgoing[int.Parse(dto.Id)].Path),
                sent => progress?.Report(
                    new SendProgress(dto.FileName, index, accepted.Count, before + sent, totalBytes)));

            using var content = new StreamContent(stream);
            using var upload = await http.PostAsync(
                UploadUrl(peer, session.SessionId, dto.Id, session.Files[dto.Id]), content, cancellationToken);
            upload.EnsureSuccessStatusCode();

            sentBefore += dto.Size;
            progress?.Report(new SendProgress(dto.FileName, index, accepted.Count, sentBefore, totalBytes));
        }
    }

    static string UploadUrl(Peer peer, string sessionId, string fileId, string token) =>
        $"{peer.BaseUrl}{LocalSendProtocol.UploadPath}" +
        $"?sessionId={Uri.EscapeDataString(sessionId)}" +
        $"&fileId={Uri.EscapeDataString(fileId)}" +
        $"&token={Uri.EscapeDataString(token)}";

    static async Task CancelAsync(HttpClient http, Peer peer, string sessionId)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var _ = await http.PostAsync(
                $"{peer.BaseUrl}{LocalSendProtocol.CancelPath}?sessionId={Uri.EscapeDataString(sessionId)}",
                null, limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Cancelling is best-effort.
        }
    }
}

/// <summary>Reports how much has been read, at most every 100 ms so a fast link does not flood the UI.</summary>
sealed class ProgressStream(Stream inner, Action<long> onRead) : Stream
{
    long _read;
    long _lastReport;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await inner.ReadAsync(buffer, cancellationToken);
        _read += count;

        if (Environment.TickCount64 - _lastReport >= 100)
        {
            _lastReport = Environment.TickCount64;
            onRead(_read);
        }

        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}

public static class MimeTypes
{
    public static string For(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".heic" => "image/heic",
        ".webp" => "image/webp",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".pdf" => "application/pdf",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };
}
