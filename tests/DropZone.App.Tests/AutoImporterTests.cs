using System.Collections.Concurrent;
using System.IO;
using DropZone.Core;
using DropZone.Mtp;

namespace DropZone.App.Tests;

public sealed class AutoImporterTests : IDisposable
{
    static readonly PhoneStatus Ready = new(true, true, "Phone"), Locked = new(true, false, "Phone");

    readonly string _root = Directory.CreateTempSubdirectory("dropzone-auto-").FullName;
    readonly Settings _settings;
    readonly FakePhone _phone = new();
    readonly PhoneGate _gate = new();
    readonly AutoImporter _importer;
    readonly ConcurrentQueue<string> _results = new();

    public AutoImporterTests()
    {
        _settings = new Settings { RootFolder = _root, AutoImportPhotos = true };
        _phone.Library.AddRange([Item("a.HEIC"), Item("b.MOV"), Item("c.JPG")]);
        _importer = new AutoImporter(_phone, _settings, _gate);
        _importer.Finished += _results.Enqueue;
        _importer.Progress += stage => { if (stage is null) Assert.False(_gate.IsBusy); };
    }

    public void Dispose()
    {
        _importer.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    static MtpItem Item(string name) => new($@"\Internal Storage\202508__\{name}", name, 0, new DateTime(2025, 8, 1));

    async Task Look(params PhoneStatus[] seen)
    {
        foreach (var status in seen)
        {
            _phone.Now = status;
            await _importer.CheckAsync();
        }
    }

    [Fact]
    public void Both_switches_are_off_by_default()
    {
        Assert.False(new Settings().AutoImportPhotos);
        Assert.False(new Settings().AutoImportVideos);
    }

    [Theory]
    [InlineData(true, false, "a.HEIC,c.JPG")]
    [InlineData(false, true, "b.MOV")]
    [InlineData(true, true, "a.HEIC,b.MOV,c.JPG")]
    [InlineData(false, false, "")]
    public async Task Each_switch_takes_its_kind(bool photos, bool videos, string expected)
    {
        (_settings.AutoImportPhotos, _settings.AutoImportVideos) = (photos, videos);

        await Look(Ready);

        Assert.Equal(expected, string.Join(",", _phone.Copied));
        Assert.Equal(expected == "" ? 0 : 1, _results.Count);
    }

    [Fact]
    public async Task Once_per_attach_waiting_for_the_unlock()
    {
        await Look(PhoneStatus.Absent, Locked, Locked);
        Assert.Empty(_results);

        await Look(Ready, Ready, Locked, Ready, PhoneStatus.Absent, Ready);
        Assert.Single(_results);
        Assert.StartsWith("Phone: 2 new file(s) imported", _results.First());

        _phone.Library.Add(Item("d.JPG"));
        await Look(PhoneStatus.Absent, PhoneStatus.Absent, Ready);
        Assert.Equal(2, _results.Count);
        Assert.StartsWith("Phone: 1 new file(s) imported", _results.Last());
    }

    [Fact]
    public async Task Never_beside_a_manual_scan_but_right_after_it()
    {
        using (_gate.TryEnter()) await Look(Ready);
        Assert.Empty(_results);

        _phone.OnScan = () => Assert.Null(_gate.TryEnter());
        await Look(Ready);
        Assert.Single(_phone.Copied, "a.HEIC");
        Assert.False(_gate.IsBusy);
    }

    [Fact]
    public async Task A_failure_is_reported_and_not_repeated()
    {
        _phone.OnScan = () => throw new InvalidOperationException("cable");

        await Look(Ready, Ready);

        Assert.Equal(["Phone: import failed - cable"], _results);
        Assert.False(_gate.IsBusy);
        Assert.False(_importer.IsImporting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_phone_that_locks_or_drops_out_during_the_walk_is_taken_up_again(bool locks)
    {
        _phone.OnScan = () => _phone.Now = locks ? Locked : PhoneStatus.Absent;
        _phone.Library.RemoveAll(i => i.Name != "a.HEIC");
        if (!locks) _phone.Library.Clear();
        await Look(Ready);

        _phone.OnScan = null;
        _phone.Library.Clear();
        _phone.Library.AddRange([Item("a.HEIC"), Item("c.JPG")]);
        await Look(Ready, Ready);

        Assert.Equal(["a.HEIC", "c.JPG"], _phone.Copied);
        Assert.Equal(locks ? 2 : 1, _results.Count);
        if (locks) Assert.Contains("goes on when", _results.First());
    }

    [Fact]
    public async Task Switches_changed_while_the_phone_is_there_count_at_the_next_look()
    {
        await Look(Ready);
        _settings.AutoImportVideos = true;
        await Look(Ready, Ready);
        Assert.Equal(["a.HEIC", "c.JPG", "b.MOV"], _phone.Copied);

        _settings.AutoImportPhotos = false;
        await Look(Ready);
        _settings.AutoImportPhotos = true;
        _phone.Library.AddRange([Item("d.JPG"), Item("e.MOV")]);
        await Look(Ready);
        Assert.Equal("d.JPG", _phone.Copied.Last());
        Assert.Equal(3, _results.Count);
    }

    [Fact]
    public async Task Can_be_stopped()
    {
        _phone.OnScan = () => { Assert.True(_importer.IsImporting); _importer.Cancel(); };

        await Look(Ready);

        Assert.Equal(["Phone: import stopped"], _results);
        Assert.Empty(_phone.Copied);
    }
}
