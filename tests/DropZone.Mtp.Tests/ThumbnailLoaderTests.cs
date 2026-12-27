using System.Collections.Concurrent;
using DropZone.Mtp;

namespace DropZone.Mtp.Tests;

public class ThumbnailLoaderTests
{
    sealed class SlowPhone : IPhoneSource
    {
        public ConcurrentQueue<string> Fetched { get; } = new();
        public SemaphoreSlim Step { get; } = new(0);
        public int AtOnce, MostAtOnce;

        public byte[]? Thumbnail(MtpItem item)
        {
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref AtOnce));
            Fetched.Enqueue(item.Name);
            Step.Wait(TimeSpan.FromSeconds(5));
            Interlocked.Decrement(ref AtOnce);
            return item.Name == "bad" ? throw new IOException("no thumbnail") : [1];
        }

        public PhoneStatus Status() => PhoneStatus.Absent;
        public void Scan(Action<MtpItem> onItem, IProgress<ScanProgress>? progress, CancellationToken ct) { }
        public void CopyTo(MtpItem item, string destinationFile, CancellationToken ct = default) { }
    }

    static MtpItem Item(string name) => new(name, name, 0, null);

    static async Task Until(Func<bool> met)
    {
        for (var i = 0; i < 200 && !met(); i++) await Task.Delay(20);
        Assert.True(met());
    }

    [Fact]
    public async Task One_at_a_time_latest_first_and_a_failure_may_ask_again()
    {
        var phone = new SlowPhone();
        var loader = new ThumbnailLoader(phone, () => false);
        var results = new ConcurrentDictionary<string, bool>();
        void Ask(string name) => loader.Request(Item(name), _ => results[name] = true, () => results[name] = false);

        Ask("first");
        await Until(() => phone.Fetched.Count == 1);
        foreach (var name in new[] { "a", "bad", "c" }) Ask(name);
        phone.Step.Release(4);
        await Until(() => results.Count == 4);

        Assert.Equal(["first", "c", "bad", "a"], phone.Fetched);
        Assert.Equal(1, phone.MostAtOnce);
        Assert.False(results["bad"]);
        Assert.True(results["a"]);
    }

    [Fact]
    public async Task Nothing_is_fetched_while_the_phone_is_busy_beyond_the_one_under_way()
    {
        var phone = new SlowPhone();
        var gate = new PhoneGate();
        var loader = new ThumbnailLoader(phone, () => gate.IsBusy);

        loader.Request(Item("under way"), _ => { }, () => { });
        await Until(() => phone.Fetched.Count == 1);

        var scan = gate.TryEnter();
        Assert.NotNull(scan);
        Assert.Null(gate.TryEnter());
        loader.Request(Item("later"), _ => { }, () => { });
        phone.Step.Release(2);
        await Task.Delay(500);
        Assert.Single(phone.Fetched);

        scan.Dispose();
        await Until(() => phone.Fetched.Count == 2);
        scan.Dispose();
        Assert.NotNull(gate.TryEnter());
    }

    [Fact]
    public async Task Only_the_latest_pictures_are_kept()
    {
        var phone = new SlowPhone();
        phone.Step.Release(1000);
        var loader = new ThumbnailLoader(phone, () => false);
        using var loaded = new SemaphoreSlim(0);
        var dropped = new ConcurrentQueue<int>();
        for (var i = 0; i < ThumbnailLoader.MaxKept + 2; i++)
        {
            var row = i;
            loader.Request(Item($"{i}"), _ => loaded.Release(), () => dropped.Enqueue(row));
            Assert.True(await loaded.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        await Until(() => dropped.Count == 2);
        Assert.Equal([0, 1], dropped);

        loader.Clear(); // a new list starts from nothing
        loader.Request(Item("new"), _ => loaded.Release(), () => { });
        Assert.True(await loaded.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(100);
        Assert.Equal(2, dropped.Count);
    }

    [Fact]
    public void Rows_scrolled_past_long_ago_are_dropped_and_may_ask_again()
    {
        var loader = new ThumbnailLoader(new SlowPhone(), () => true);
        var dropped = new List<int>();
        for (var i = 0; i < ThumbnailLoader.MaxWaiting + 3; i++)
        {
            var row = i;
            loader.Request(Item($"{i}"), _ => { }, () => dropped.Add(row));
        }

        Assert.Equal([0, 1, 2], dropped);
    }
}
