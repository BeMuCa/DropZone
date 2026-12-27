using DropZone.Mtp;

namespace DropZone.Mtp.Tests;

public class MediaFilterTests
{
    static MtpItem Item(string name, int? year = null, int month = 1) =>
        new($@"\Internal Storage\x\{name}", name, 0, year is { } y ? new DateTime(y, month, 1) : null);

    static readonly MtpItem[] Library =
    [
        Item("a.HEIC", 2025, 9), Item("b.MOV", 2025, 9), Item("c.HEIC", 2025, 8),
        Item("d.HEIC", 2025, 7), Item("e.MOV", 2024, 12), Item("f.HEIC")
    ];

    static string Names(IEnumerable<MtpItem> items) => string.Concat(items.Select(i => i.Name[0]));

    [Theory]
    [InlineData("all", null, 0, "abcdef")]
    [InlineData(null, null, 0, "abcdef")]
    [InlineData("photos", null, 0, "acdf")]
    [InlineData(" Videos ", null, 0, "be")]
    [InlineData("all", "2025-08", 0, "abc")]
    [InlineData("photos", "2025-08", 0, "ac")]
    [InlineData("photos", null, 2, "ac")]
    [InlineData("videos", "2024-01", 1, "b")]
    [InlineData("all", "2026-01", 0, "")]
    public void Picks_the_newest_that_match(string? kind, string? since, int limit, string expected)
    {
        var found = new FakePhoneSource(Library).EnumerateNewest(MediaFilter.Parse(kind, since), limit);

        Assert.Equal(expected, Names(found));
    }

    [Fact]
    public void The_walk_ends_at_the_first_file_that_is_too_old()
    {
        var folders = new List<int>();
        new FakePhoneSource(Library).EnumerateNewest(
            MediaFilter.Parse("all", "2025-08"), progress: new Sync(p => folders.Add(p.FilesFound)));

        Assert.Equal(4, folders.Count);
    }

    [Fact]
    public void Stopping_from_outside_is_still_a_cancellation()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            new FakePhoneSource(Library).EnumerateNewest(new MediaFilter(), cancellationToken: stopped.Token));
    }

    [Fact]
    public void Both_months_are_included()
    {
        var filter = new MediaFilter(FromMonth: new DateTime(2025, 7, 20), ToMonth: new DateTime(2025, 8, 3));

        Assert.Equal("cd", Names(Library.Where(filter.Matches)));
    }

    [Theory]
    [InlineData("music", null)]
    [InlineData("all", "2025-13")]
    [InlineData("all", "August")]
    [InlineData("all", "2025-08-01")]
    public void Nonsense_is_refused(string? kind, string? since) =>
        Assert.Throws<ArgumentException>(() => MediaFilter.Parse(kind, since));

    [Fact]
    public void An_unknown_size_is_not_listed_as_zero_bytes()
    {
        Assert.DoesNotContain("bytes", Item("a.HEIC", 2025, 9).Describe());
        Assert.Contains("2025-09", Item("a.HEIC", 2025, 9).Describe());
        Assert.Contains("bytes", (Item("a.HEIC") with { Size = 5 }).Describe());
    }

    sealed class Sync(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }
}
