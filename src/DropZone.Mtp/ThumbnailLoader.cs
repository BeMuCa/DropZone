namespace DropZone.Mtp;

/// <summary>
/// Fetches thumbnails one at a time, the latest request first, because that is the row on screen
/// now. The phone holds one conversation, so nothing is fetched while it is busy with a scan or an
/// import; one that starts meanwhile waits for a single thumbnail at most.
/// </summary>
public sealed class ThumbnailLoader(IPhoneSource source, Func<bool> phoneIsBusy)
{
    /// <summary>More than fits on screen. Older requests belong to rows scrolled past long ago.</summary>
    public const int MaxWaiting = 60;

    /// <summary>A library has thousands. Older pictures belong to rows scrolled past, which ask again when they are back.</summary>
    public const int MaxKept = 300;

    static readonly TimeSpan BusyPause = TimeSpan.FromMilliseconds(300);

    readonly Lock _gate = new();
    readonly LinkedList<(MtpItem Item, Action<byte[]?> Loaded, Action Dropped)> _waiting = new();
    readonly Queue<Action> _kept = new();
    bool _working;

    /// <summary>
    /// Calls back on another thread: <paramref name="loaded"/> with the picture, or null when the phone
    /// has none; <paramref name="dropped"/> when it is worth asking again: newer requests pushed this one
    /// out, the phone was locked or gone, or, after <paramref name="loaded"/>, too many newer pictures came.
    /// </summary>
    public void Request(MtpItem item, Action<byte[]?> loaded, Action dropped)
    {
        Action? pushedOut = null;
        lock (_gate)
        {
            _waiting.AddLast((item, loaded, dropped));
            if (_waiting.Count > MaxWaiting)
            {
                pushedOut = _waiting.First!.Value.Dropped;
                _waiting.RemoveFirst();
            }

            if (!_working)
            {
                _working = true;
                _ = Task.Run(WorkAsync);
            }
        }

        pushedOut?.Invoke();
    }

    /// <summary>Forgets what is waiting, for a list that is about to be replaced.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _waiting.Clear();
            _kept.Clear();
        }
    }

    async Task WorkAsync()
    {
        while (true)
        {
            while (phoneIsBusy()) await Task.Delay(BusyPause);

            (MtpItem Item, Action<byte[]?> Loaded, Action Dropped) next;
            lock (_gate)
            {
                if (_waiting.Last is not { } last)
                {
                    _working = false;
                    return;
                }

                next = last.Value;
                _waiting.RemoveLast();
            }

            byte[]? picture;
            try
            {
                picture = source.Thumbnail(next.Item);
            }
            catch (Exception)
            {
                next.Dropped();
                continue;
            }

            next.Loaded(picture);
            if (picture is null) continue;

            Action? oldest = null;
            lock (_gate)
            {
                _kept.Enqueue(next.Dropped);
                if (_kept.Count > MaxKept) oldest = _kept.Dequeue();
            }

            oldest?.Invoke();
        }
    }
}
