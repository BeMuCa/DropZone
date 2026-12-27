using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DropZone.Core;
using DropZone.LocalSend;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace DropZone.App;

/// <summary>
/// A few plain requests an iPhone's Shortcuts app can make: file something, list the folders, run a
/// script. Plain HTTP on a port of its own, because Shortcuts is not expected to accept the
/// self-signed certificate of the LocalSend port. So the token is all that protects it, and anyone
/// who can listen on the network can read it.
/// </summary>
public sealed class ShortcutServer(
    Settings settings, ReceivedFiler filer, ScriptRegistry scripts, TimeProvider? time = null) : IAsyncDisposable
{
    const int MaxRequestBytes = 64 * 1024;
    const int MaxWrongTokens = 5;
    static readonly TimeSpan WrongTokenPause = TimeSpan.FromMinutes(5);

    /// <summary>How this PC shows them in the history, and the sender a filing rule can name.</summary>
    static readonly DeviceInfo Sender = new() { Alias = "Shortcut", DeviceType = "mobile" };

    sealed record RunRequest(string? Command);

    sealed record WrongTokens(int Count, DateTimeOffset Last);

    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, WrongTokens> _wrongTokens = new();
    readonly Lock _folderGate = new();
    WebApplication? _app;

    /// <summary>The iPhone gives up on a request after about a minute, so the answer has to come before that.</summary>
    internal int RunWaitSeconds { get; init; } = 45;

    /// <summary>The port it really listens on, which differs from the one asked for only when that was 0.</summary>
    public int Port { get; private set; }

    /// <summary>Something was filed and is in the history.</summary>
    public event Action? Filed;

    public event Action<ScriptInvocation>? ScriptInvoked;

    public async Task StartAsync(int port)
    {
        // The content root is set for the same reason as in LocalSendReceiver.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "DropZone",
            ContentRootPath = Path.GetTempPath()
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(port);
            k.Limits.MaxRequestBodySize = MaxRequestBytes; // lifted for uploads
        });

        var app = _app = builder.Build();

        // In front of everything, so that no request exists that is not checked.
        app.Use(async (ctx, next) =>
        {
            if (Refusal(ctx) is { } refused) await refused.ExecuteAsync(ctx);
            else await next(ctx);
        });

        app.MapPost("/upload", (Delegate)UploadAsync);
        app.MapGet("/folders", () => Results.Json(new { folders = Folders() }));
        app.MapPost("/run", (Delegate)RunAsync);

        await app.StartAsync();
        Port = new Uri(app.Urls.First()).Port;
    }

    /// <summary>Everything is answered with a "message", which a shortcut can show as it is.</summary>
    static IResult Answer(int status, string message) => Results.Json(new { message }, statusCode: status);

    IResult? Refusal(HttpContext ctx)
    {
        // Browsers add it when a web page is behind the request. Shortcuts has no page.
        if (ctx.Request.Headers.ContainsKey(HeaderNames.Origin))
            return Answer(StatusCodes.Status403Forbidden, "Requests from web pages are refused");

        var address = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
        var now = _time.GetUtcNow();
        if (_wrongTokens.TryGetValue(address, out var wrong) && wrong.Count >= MaxWrongTokens && !IsOver(wrong))
            return Answer(StatusCodes.Status429TooManyRequests, "Too many wrong tokens, wait 5 minutes");

        var given = ctx.Request.Headers.Authorization.ToString();
        if (given.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) given = given["Bearer ".Length..].Trim();

        var expected = settings.ShortcutToken;
        if (expected.Length > 0 &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
        {
            _wrongTokens.TryRemove(address, out _);
            return null;
        }

        if (given.Length > 0)
        {
            foreach (var old in _wrongTokens.Where(p => IsOver(p.Value))) _wrongTokens.TryRemove(old);
            _wrongTokens.AddOrUpdate(address, new WrongTokens(1, now), (_, w) => new WrongTokens(w.Count + 1, now));
        }

        return Answer(StatusCodes.Status401Unauthorized, "The token is missing or wrong");

        bool IsOver(WrongTokens w) => now - w.Last >= WrongTokenPause;
    }

    // ---------- files ----------

    async Task<IResult> UploadAsync(HttpContext ctx)
    {
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type) ||
            !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 } boundary)
            return Answer(StatusCodes.Status400BadRequest, "Send the files as a form");

        ctx.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = null; // videos are large

        var files = new List<ReceivedFile>();
        var written = new List<string>();
        string? arrivedIn = null;
        var keep = false;
        try
        {
            arrivedIn = CreateTransferFolder();
            string? wanted = null;

            // The folder may come after the files, so where they go is only settled at the end.
            var reader = new MultipartReader(boundary, ctx.Request.Body);
            while (await reader.ReadNextSectionAsync(ctx.RequestAborted) is { } section)
            {
                if (section.GetContentDispositionHeader() is not { } part) continue;

                if (part.IsFileDisposition())
                {
                    var name = SafeFileName.Of(HeaderUtilities.RemoveQuotes(
                        part.FileNameStar.HasValue ? part.FileNameStar : part.FileName).Value);
                    var target = SafeFileName.Deduplicate(SafeFileName.ResolveInside(arrivedIn, name));

                    await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                    written.Add(target);
                    await section.Body.CopyToAsync(output, ctx.RequestAborted);

                    files.Add(new ReceivedFile(new FileDto { FileName = name, Size = output.Length }, target, "", Sender, false));
                }
                else if (HeaderUtilities.RemoveQuotes(part.Name).Equals("folder", StringComparison.OrdinalIgnoreCase))
                {
                    wanted = await ReadShortAsync(section.Body, ctx.RequestAborted);
                }
            }

            if (files.Count == 0) return Answer(StatusCodes.Status400BadRequest, "There is no file in the request");

            var targetFolder = "";
            if (!string.IsNullOrEmpty(wanted) && !SafeFolder.TryResolve(settings.ReceivedFolder, wanted, out targetFolder))
                return Answer(StatusCodes.Status400BadRequest, $"\"{wanted}\" cannot be used as a folder name");

            keep = true;
            var entry = filer.Take(
                new CompletedTransfer("", Sender, files, arrivedIn, SenderVerified: false),
                string.IsNullOrEmpty(wanted) ? null : wanted)!; // there are files, checked above
            Filed?.Invoke();

            var stayed = targetFolder.Length > 0 && entry.Files.Any(f =>
                !f.Path.StartsWith(targetFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            return Results.Json(new
            {
                message = $"{files.Count} file(s) saved in {BelowReceived(entry.Folder!)}" +
                          (stayed ? $", because {wanted} could not be used" : ""),
                files = entry.Files.Select(f => BelowReceived(f.Path))
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) // not a form, or a device name as file name
        {
            return Answer(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Answer(StatusCodes.Status500InternalServerError, $"{(keep ? "Saved, but" : "Nothing was saved")}: {ex.Message}");
        }
        finally
        {
            if (!keep && arrivedIn is not null) Discard(arrivedIn, written);
        }
    }

    /// <summary>A dated folder of its own for every request, also for two in the same second.</summary>
    string CreateTransferFolder()
    {
        lock (_folderGate)
        {
            var wanted = Path.Combine(settings.ReceivedFolder, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss} {Sender.Alias}");
            var folder = wanted;
            for (var i = 2; Directory.Exists(folder); i++) folder = $"{wanted} ({i})";

            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    /// <summary>Longer than any folder name may be is enough to have it refused.</summary>
    static async Task<string> ReadShortAsync(Stream body, CancellationToken token)
    {
        var buffer = new byte[1024];
        var read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        return Encoding.UTF8.GetString(buffer, 0, read).Trim();
    }

    static void Discard(string folder, List<string> written)
    {
        try
        {
            foreach (var path in written) File.Delete(path);
            Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Whoever holds the file open keeps it; the request has failed either way.
        }
    }

    string BelowReceived(string path) =>
        Path.GetRelativePath(settings.ReceivedFolder, path) is var relative && relative == "."
            ? "Received"
            : relative.Replace('\\', '/');

    /// <summary>
    /// The folders somebody named. The dated ones hold a single transfer each and would bury them.
    /// Junctions are left out: they can lead in circles.
    /// </summary>
    List<string> Folders()
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };
        var found = new List<string>();
        if (Directory.Exists(settings.ReceivedFolder)) Collect(settings.ReceivedFolder);
        return found;

        void Collect(string parent)
        {
            foreach (var folder in Directory.EnumerateDirectories(parent, "*", options).Order(StringComparer.CurrentCultureIgnoreCase))
            {
                var name = BelowReceived(folder);
                if (DatedFolder.Is(name) || !SafeFolder.TryResolve(settings.ReceivedFolder, name, out _)) continue;

                found.Add(name);
                Collect(folder);
            }
        }
    }

    // ---------- scripts ----------

    async Task<IResult> RunAsync(HttpContext ctx)
    {
        RunRequest? request = null;
        try
        {
            request = await ctx.Request.ReadFromJsonAsync<RunRequest>(ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            // Answered like a request without a command.
        }

        if (string.IsNullOrWhiteSpace(request?.Command))
            return Answer(StatusCodes.Status400BadRequest, "Send JSON with a \"command\", for example \"Timer 5\"");

        // The token stands for the pairing: whoever has it was given it at this PC.
        var decision = ScriptGate.Evaluate(request.Command, settings.AllowRemoteScripts, scripts, senderPaired: true);

        if (decision.Outcome is ScriptGateOutcome.NotACommand or ScriptGateOutcome.HelpRequested)
            return Answer(StatusCodes.Status404NotFound, "There is no script of that name");

        if (!decision.IsAllowed)
        {
            ScriptInvoked?.Invoke(new ScriptInvocation(request.Command, Sender.Alias, false, decision.Detail));
            return Answer(StatusCodes.Status403Forbidden, decision.Detail);
        }

        var name = decision.Script!.DisplayName;
        ScriptRun run;
        try
        {
            run = scripts.Run(decision.Script, decision.Arguments);
        }
        catch (Exception ex)
        {
            ScriptInvoked?.Invoke(new ScriptInvocation(name, Sender.Alias, false, ex.Message));
            return Answer(StatusCodes.Status500InternalServerError, $"{name} did not start: {ex.Message}");
        }

        ScriptInvoked?.Invoke(new ScriptInvocation(name, Sender.Alias, true, "Started"));
        await run.WaitAsync(RunWaitSeconds, ctx.RequestAborted);

        var status = run.Status;
        return Results.Json(new
        {
            message = $"{name}: {status}",
            status,
            exitCode = status == "running" ? null : run.ExitCode, // it may end between the two
            output = run.Output
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
