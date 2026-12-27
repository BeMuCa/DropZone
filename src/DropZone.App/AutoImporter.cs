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
    bool _doneForThisAttach;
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
        if (!settings.AutoImportPhotos && !settings.AutoImportVideos)
        {
            // Switching it on counts as an attach for a phone that is already there.
            _doneForThisAttach = false;
            return;
        }

        if (gate.IsBusy) return;

        PhoneStatus status;
        try { status = source.Status(); }
        catch (Exception) { return; } // vanished while we looked; the next look tells

        if (!status.Connected)
        {
            if (++_absences >= AbsencesUntilGone) _doneForThisAttach = false;
            return;
        }

        _absences = 0;
        if (!status.Unlocked || _doneForThisAttach) return;

        string result;
        using (var lease = gate.TryEnter())
        {
            if (lease is null) return; // somebody was quicker; the next look tries again

            _doneForThisAttach = true;
            result = await ImportAsync(status.Describe());
        }

        // Only now: whoever hears that it is over may want the phone next.
        Progress?.Invoke(null);
        if (!_closing.IsCancellationRequested) Finished?.Invoke(result);
    }

    async Task<string> ImportAsync(string phone)
    {
        var kind = (settings.AutoImportPhotos, settings.AutoImportVideos) switch
        {
            (true, false) => MediaKind.Photo,
            (false, true) => MediaKind.Video,
            _ => (MediaKind?)null
        };

        using var import = _import = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        try
        {
            Progress?.Invoke($"Looking for new files on {phone}");

            var items = await Task.Run(() => source.EnumerateNewest(
                new MediaFilter(kind),
                progress: new Relay<ScanProgress>(p => Progress?.Invoke($"Automatic import: {p.Stage}")),
                cancellationToken: import.Token), import.Token);

            var done = await new PhoneImporter(source, new FileImportLedger(settings.LedgerPath)).ImportAsync(
                items, settings.PhotoFolder,
                new Relay<ImportProgress>(p => Progress?.Invoke($"Automatic import: {p.Stage} ({p.Done}/{p.Total})")),
                import.Token);

            return Describe(phone, done);
        }
        catch (OperationCanceledException)
        {
            return $"{phone}: import stopped";
        }
        catch (Exception ex)
        {
            return $"{phone}: import failed - {ex.Message}";
        }
        finally
        {
            _import = null;
        }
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
