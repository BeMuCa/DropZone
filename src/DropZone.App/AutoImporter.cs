using DropZone.Core;
using DropZone.Mtp;

namespace DropZone.App;

/// <summary>
/// Imports new photos and videos when an iPhone is attached and unlocked: once per attach, and
/// never beside a scan or import someone started by hand.
/// </summary>
public sealed class AutoImporter(IPhoneSource source, Settings settings, PhoneGate gate) : IDisposable
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Windows drops the phone for a moment when it is unlocked or trusted. Only a longer absence is
    /// an unplugged cable.
    /// </summary>
    const int AbsencesUntilGone = 2;

    readonly CancellationTokenSource _closing = new();
    CancellationTokenSource? _import;
    bool _photosDone, _videosDone;
    int _absences;

    /// <summary>What it is doing, or null when it is not importing. Raised on any thread.</summary>
    public event Action<string?>? Progress;

    /// <summary>One line about a finished import, for a notification. Raised on any thread.</summary>
    public event Action<string>? Finished;

    public bool IsImporting => _import is not null;

    public void Start() => _ = Task.Run(async () =>
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(_closing.Token)) await CheckAsync();
        }
        catch (OperationCanceledException)
        {
            // Closing.
        }
    });

    /// <summary>Stops the import under way. The next attach starts another.</summary>
    public void Cancel()
    {
        try { _import?.Cancel(); }
        catch (ObjectDisposedException) { /* just finished */ }
    }

    public async Task CheckAsync()
    {
        // Read once: the person may change them while the phone is asked.
        var (photos, videos) = (settings.AutoImportPhotos, settings.AutoImportVideos);

        // A switch that was off counts as an attach for a phone that is already there.
        _photosDone &= photos;
        _videosDone &= videos;
        if (!photos && !videos) return;

        if (gate.IsBusy) return;

        PhoneStatus status;
        try { status = source.Status(); }
        catch (Exception) { return; } // vanished while we looked; the next look tells

        if (!status.Connected)
        {
            if (++_absences >= AbsencesUntilGone) _photosDone = _videosDone = false;
            return;
        }

        _absences = 0;
        photos &= !_photosDone;
        videos &= !_videosDone;
        if (!status.Unlocked || (!photos && !videos)) return;

        MediaKind? kind = photos && videos ? null : photos ? MediaKind.Photo : MediaKind.Video;
        string? result;
        using (var lease = gate.TryEnter())
        {
            if (lease is null) return; // somebody was quicker; the next look tries again

            (result, var complete) = await ImportAsync(status.Describe(), kind);
            _photosDone |= photos && complete;
            _videosDone |= videos && complete;
        }

        // Only now: whoever hears that it is over may want the phone next.
        Progress?.Invoke(null);
        if (result is not null && !_closing.IsCancellationRequested) Finished?.Invoke(result);
    }

    /// <summary>
    /// Not complete when the phone was locked or unplugged on the way: the import goes on once it is
    /// back, and there is only something to tell if files were copied.
    /// </summary>
    async Task<(string? Result, bool Complete)> ImportAsync(string phone, MediaKind? kind)
    {
        using var import = _import = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        try
        {
            Progress?.Invoke($"Looking for new files on {phone}");

            var sawFolders = false;
            var items = await Task.Run(() => source.EnumerateNewest(
                new MediaFilter(kind),
                progress: new Relay<ScanProgress>(p =>
                {
                    sawFolders |= p.FoldersTotal > 0;
                    Progress?.Invoke($"Automatic import: {p.Stage}");
                }),
                cancellationToken: import.Token), import.Token);

            // A phone that locks during the walk does not fail it, the rest is just missing.
            var walkedAll = sawFolders && IsReady();

            var done = await new PhoneImporter(source, new FileImportLedger(settings.LedgerPath)).ImportAsync(
                items, settings.PhotoFolder,
                new Relay<ImportProgress>(p => Progress?.Invoke($"Automatic import: {p.Stage} ({p.Done}/{p.Total})")),
                import.Token);

            if (walkedAll && (done.Failed == 0 || IsReady())) return (Describe(phone, done), true);

            return (done.Copied == 0
                ? null
                : $"{phone}: {done.Copied} new file(s) imported so far, goes on when the phone is unlocked", false);
        }
        catch (OperationCanceledException)
        {
            return ($"{phone}: import stopped", true);
        }
        catch (Exception ex)
        {
            return IsReady() ? ($"{phone}: import failed - {ex.Message}", true) : (null, false);
        }
        finally
        {
            _import = null;
        }
    }

    bool IsReady()
    {
        try { return source.Status() is { Connected: true, Unlocked: true }; }
        catch (Exception) { return false; }
    }

    static string Describe(string phone, ImportResult done) =>
        done is { Copied: 0, Failed: 0 }
            ? $"{phone}: nothing new to import"
            : $"{phone}: {done.Copied} new file(s) imported, {Human.Bytes(done.BytesCopied)}" +
              (done.Failed == 0 ? "" : $", {done.Failed} failed");

    /// <summary>Progress of T would queue reports, and a late one would overwrite the end.</summary>
    sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    public void Dispose() => _closing.Cancel();
}
