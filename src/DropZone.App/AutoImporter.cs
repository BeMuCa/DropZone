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

    const int FruitlessUntilGivenUp = 3;

    readonly CancellationTokenSource _closing = new();
    CancellationTokenSource? _import;
    bool _photosDone, _videosDone;
    int _absences;
    int _fruitless;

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
            if (++_absences >= AbsencesUntilGone)
            {
                _photosDone = _videosDone = false;
                _fruitless = 0;
            }

            return;
        }

        _absences = 0;
        if (!status.Unlocked)
        {
            _fruitless = 0; // locking is why the last tries brought nothing
            return;
        }

        photos &= !_photosDone;
        videos &= !_videosDone;
        if (!photos && !videos) return;
        if (OthersImport()) return; // the next look tries again

        MediaKind? kind = photos && videos ? null : photos ? MediaKind.Photo : MediaKind.Video;
        string? result;
        using (var lease = gate.TryEnter())
        {
            if (lease is null) return; // somebody was quicker; the next look tries again

            (result, var complete) = await ImportAsync(status.Describe(), kind);
            _photosDone |= photos && complete;
            _videosDone |= videos && complete;
            if (complete) _fruitless = 0;
        }

        // Only now: whoever hears that it is over may want the phone next.
        Progress?.Invoke(null);
        if (result is not null && !_closing.IsCancellationRequested) Finished?.Invoke(result);
    }

    /// <summary>Whether an agent is importing. Asked before the walk, which takes minutes.</summary>
    bool OthersImport()
    {
        try
        {
            new FileImportLedger(settings.LedgerPath).Open().Dispose();
            return false;
        }
        catch (ImportRunningException) { return true; }
        catch (Exception) { return false; } // the import runs into the same and reports it
    }

    /// <summary>
    /// A phone that locks on the way does not fail the walk: folders and files are just missing. So
    /// whatever is missing makes the import incomplete, and the next look tries again for as long as
    /// that brings new files.
    /// </summary>
    async Task<(string? Result, bool Complete)> ImportAsync(string phone, MediaKind? kind)
    {
        using var import = _import = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var copied = 0;
        string missing;
        try
        {
            Progress?.Invoke($"Looking for new files on {phone}");

            var walk = new ScanProgress("", 0, 0, 0);
            var items = await Task.Run(() => source.EnumerateNewest(
                new MediaFilter(kind),
                progress: new Relay<ScanProgress>(p =>
                {
                    walk = p;
                    Progress?.Invoke($"Automatic import: {p.Stage}");
                }),
                cancellationToken: import.Token), import.Token);

            var done = await new PhoneImporter(source, new FileImportLedger(settings.LedgerPath)).ImportAsync(
                items, settings.PhotoFolder,
                new Relay<ImportProgress>(p => Progress?.Invoke($"Automatic import: {p.Stage} ({p.Done}/{p.Total})")),
                import.Token);

            copied = done.Copied;
            missing = walk.FoldersTotal == 0 ? "no folders found"
                : walk.FoldersUnread > 0 ? $"{walk.FoldersUnread} folder(s) could not be read"
                : done.Failed > 0 ? $"{done.Failed} file(s) failed"
                : "";

            if (missing.Length == 0)
                return (copied == 0
                    ? $"{phone}: nothing new to import"
                    : $"{phone}: {copied} new file(s) imported, {Human.Bytes(done.BytesCopied)}", true);
        }
        catch (ImportRunningException)
        {
            return (null, false); // started during the walk; the next look tries again
        }
        catch (Exception ex)
        {
            missing = ex.Message;
        }
        finally
        {
            _import = null;
        }

        // Asked here, not in a catch: Stop during the last copy throws nothing.
        if (import.IsCancellationRequested) return ($"{phone}: import stopped", true);

        if (copied > 0)
        {
            _fruitless = 0;
            return ($"{phone}: {copied} new file(s) imported so far, trying again: {missing}", false);
        }

        return ++_fruitless < FruitlessUntilGivenUp ? (null, false) : ($"{phone}: import incomplete - {missing}", true);
    }

    /// <summary>Progress of T would queue reports, and a late one would overwrite the end.</summary>
    sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    public void Dispose() => _closing.Cancel();
}
