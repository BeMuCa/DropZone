using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using DropZone.LocalSend;
using DropZone.Mtp;

namespace DropZone.Cli;

public delegate Task<(IReadOnlyList<Peer> Peers, string? BindFailure)> Discover(int seconds, CancellationToken cancellationToken);

/// <summary>
/// The commands, apart from the process they run in. Results go to <paramref name="output"/> and
/// everything else to <paramref name="error"/>, so --json leaves one JSON document on stdout.
/// Exit codes: 0 done, 1 failed or nothing there, 2 wrong usage.
/// </summary>
public sealed class CliApp(
    TextWriter output, TextWriter error, IPhoneSource phone,
    Func<(DeviceInfo Self, X509Certificate2 Identity)> whoWeAre, Discover? discover = null)
{
    const string Usage = """
        usage:
          DropZone.Cli status   [--json]
          DropZone.Cli scan     [--json]
          DropZone.Cli import   <folder> [count]
          DropZone.Cli discover [--json] [--seconds <n>]
          DropZone.Cli send     <peer> <path...> [--pin <pin>]
          DropZone.Cli text     <peer> <message> [--pin <pin>]

        <peer> is an alias, the start of a fingerprint, or an IPv4 address with an optional :port.
        Put -- before an argument that starts with --.
        """;

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    sealed class UsageException(string message) : Exception(message);

    sealed record Options(List<string> Words, bool AsJson, string? Pin, int? Seconds);

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        try
        {
            var options = Parse(args);
            var command = options.Words.FirstOrDefault() ?? "status";
            var words = options.Words.Skip(1).ToList();

            if (options.AsJson && command is not ("status" or "scan" or "discover"))
                throw new UsageException("--json works with status, scan and discover.");
            if (options.Pin is not null && command is not ("send" or "text"))
                throw new UsageException("--pin works with send and text.");

            if (options.Seconds is not null && command != "discover")
                throw new UsageException("--seconds works with discover.");

            return (command, words.Count) switch
            {
                ("status", 0) => Status(options.AsJson),
                ("scan", 0) => Scan(options.AsJson, cancellationToken),
                ("import", <= 2) => await ImportAsync(words, cancellationToken),
                ("discover", 0) => await DiscoverAsync(options, cancellationToken),
                ("send", >= 2) => await SendAsync(words[0], words[1..], options.Pin, cancellationToken),
                ("text", 2) => await TextAsync(words[0], words[1], options.Pin, cancellationToken),
                _ => throw new UsageException($"Cannot run \"{string.Join(' ', args)}\".")
            };
        }
        catch (UsageException ex)
        {
            error.WriteLine(ex.Message);
            error.WriteLine(Usage);
            return 2;
        }
        catch (OperationCanceledException)
        {
            error.WriteLine(cancellationToken.IsCancellationRequested ? "Cancelled." : "The other device did not answer in time.");
            return 1;
        }
        catch (PinRequiredException ex)
        {
            error.WriteLine($"{ex.Message} Pass it with --pin.");
            return 1;
        }
        catch (Exception ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
    }

    static Options Parse(string[] args)
    {
        var words = new List<string>();
        var asJson = false;
        string? pin = null;
        int? seconds = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--":
                    words.AddRange(args[(i + 1)..]);
                    return new Options(words, asJson, pin, seconds);
                case "--json":
                    asJson = true;
                    break;
                case "--pin" when i + 1 < args.Length:
                    pin = args[++i];
                    break;
                case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], out var given) && given is >= 1 and <= 30:
                    seconds = given;
                    i++;
                    break;
                case "--seconds":
                    throw new UsageException("--seconds takes a number from 1 to 30.");
                case var word when word.StartsWith("--"):
                    throw new UsageException($"\"{word}\" is unknown or lacks its value.");
                case var word:
                    words.Add(word);
                    break;
            }
        }

        return new Options(words, asJson, pin, seconds);
    }

    void WriteJson<T>(T value) => output.WriteLine(JsonSerializer.Serialize(value, Json));

    int Status(bool asJson)
    {
        var status = phone.Status();

        if (asJson) WriteJson(new { status.Connected, status.Unlocked, status.Name, Summary = status.Describe() });
        else
        {
            output.WriteLine($"connected : {status.Connected}");
            output.WriteLine($"unlocked  : {status.Unlocked}");
            output.WriteLine($"name      : {status.Name ?? "-"}");
            output.WriteLine($"=> {status.Describe()}");
        }

        return status is { Connected: true, Unlocked: true } ? 0 : 1;
    }

    int Scan(bool asJson, CancellationToken cancellationToken)
    {
        var walk = new Walk(error);
        var scanned = phone.EnumerateMedia(walk, cancellationToken);

        if (asJson)
        {
            WriteJson(scanned.Select(item => new
            {
                item.Name, item.Path, Month = item.Modified?.ToString("yyyy-MM"),
                Kind = MediaClassifier.Classify(item.Name).ToString().ToLowerInvariant(),
                Size = item.Size > 0 ? item.Size : (long?)null
            }));
        }
        else
        {
            output.WriteLine($"media files found: {scanned.Count}");
            foreach (var item in scanned.Take(10)) output.WriteLine($"  {item.Describe()}");
            if (scanned.Count > 10) output.WriteLine($"  … and {scanned.Count - 10} more");
        }

        return walk.SawEverything() && scanned.Count > 0 ? 0 : 1;
    }

    async Task<int> ImportAsync(List<string> words, CancellationToken cancellationToken)
    {
        var destination = words.ElementAtOrDefault(0) ?? Path.Combine(Path.GetTempPath(), "dropzone-import");

        // A full library is thousands of files, so allow importing just the newest few.
        var limit = 0;
        if (words.Count > 1 && (!int.TryParse(words[1], out limit) || limit < 1))
            throw new UsageException($"\"{words[1]}\" is not a number of files.");

        output.WriteLine($"importing into {destination}{(limit > 0 ? $" (newest {limit})" : "")}");

        var ledger = new FileImportLedger(Path.Combine(destination, ".dropzone-ledger.txt"));
        ledger.Open().Dispose(); // before the walk, which takes minutes; the import itself asks again
        var walk = new Walk(error);
        var picked = phone.EnumerateNewest(new MediaFilter(), limit, walk, cancellationToken);
        output.WriteLine($"  selected {picked.Count} file(s)");

        var result = await new PhoneImporter(phone, ledger).ImportAsync(
            picked, destination, new Progress<ImportProgress>(p => error.WriteLine($"  {p.Stage}")), cancellationToken);

        output.WriteLine($"copied={result.Copied} skipped={result.Skipped} failed={result.Failed} bytes={result.BytesCopied:N0}");
        foreach (var problem in result.Errors.Take(10)) error.WriteLine($"  error: {problem}");
        return walk.SawEverything() && picked.Count > 0 && result.Failed == 0 ? 0 : 1;
    }

    /// <summary>Shows how a scan goes and remembers whether the phone hid something, as it does when it locks.</summary>
    sealed class Walk(TextWriter error) : IProgress<ScanProgress>
    {
        int _unread;

        public void Report(ScanProgress p)
        {
            _unread = p.FoldersUnread;
            error.WriteLine($"  {p.Stage} — {p.FilesFound} found ({p.FoldersDone}/{p.FoldersTotal})");
        }

        public bool SawEverything()
        {
            if (_unread > 0) error.WriteLine($"{_unread} folder(s) could not be read. Is the phone locked?");
            return _unread == 0;
        }
    }

    Task<(IReadOnlyList<Peer> Peers, string? BindFailure)> FindPeersAsync(int seconds, CancellationToken cancellationToken)
    {
        if (discover is not null) return discover(seconds, cancellationToken);

        var (self, identity) = whoWeAre();
        return PeerLookup.DiscoverAsync(self, identity, seconds, cancellationToken);
    }

    async Task<int> DiscoverAsync(Options options, CancellationToken cancellationToken)
    {
        var (peers, _) = await FindPeersAsync(options.Seconds ?? 3, cancellationToken);

        if (options.AsJson)
            WriteJson(peers.Select(p => new { p.Alias, Address = p.Address.ToString(), p.Port, p.Protocol, p.Fingerprint }));
        else if (peers.Count == 0)
            output.WriteLine("No device answered.");
        else
            foreach (var p in peers)
                output.WriteLine($"{p.Alias,-20} {p.Address}:{p.Port}  {p.Protocol}  {p.ShortFingerprint}");

        return peers.Count > 0 ? 0 : 1;
    }

    async Task<Peer> ResolveAsync(string key, CancellationToken cancellationToken)
    {
        var parts = key.Split(':');
        var port = LocalSendProtocol.DefaultPort;

        if (PeerProbe.TryParseAddress(parts[0], out var address) &&
            (parts.Length == 1 || (parts.Length == 2 && int.TryParse(parts[1], out port) && port is > 0 and < 65536)))
        {
            var (self, identity) = whoWeAre();
            return await new PeerProbe(self, identity).FindAsync(address, port)
                   ?? throw new IOException($"No other LocalSend device answers at {address}:{port}.");
        }

        var (peers, bindFailure) = await FindPeersAsync(3, cancellationToken);

        return peers.Find(key) ?? throw new IOException(peers.Count == 0
            ? "No device answered. Try its IP address." +
              (bindFailure is null ? "" : $" The discovery port is taken by another app: {bindFailure}")
            : $"No device matched \"{key}\". Visible: {string.Join(", ", peers.Select(p => p.Alias))}");
    }

    async Task<int> SendAsync(string key, List<string> paths, string? pin, CancellationToken cancellationToken)
    {
        var missing = paths.Where(path => !Path.Exists(path)).ToList();
        if (missing.Count > 0) throw new IOException($"Not found: {string.Join(", ", missing)}");

        var peer = await ResolveAsync(key, cancellationToken);
        var (self, identity) = whoWeAre();
        var result = await new LocalSendSender(self, identity).SendAsync(peer, paths, null, cancellationToken, pin);

        output.WriteLine($"Sent {result} to {peer.Alias} ({peer.Address}).");
        return result.Complete ? 0 : 1;
    }

    async Task<int> TextAsync(string key, string message, string? pin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message)) throw new UsageException("The message is empty.");

        var peer = await ResolveAsync(key, cancellationToken);
        var (self, identity) = whoWeAre();
        await new LocalSendSender(self, identity).SendTextAsync(peer, message, cancellationToken, pin);

        output.WriteLine($"Sent to {peer.Alias} ({peer.Address}).");
        return 0;
    }
}
