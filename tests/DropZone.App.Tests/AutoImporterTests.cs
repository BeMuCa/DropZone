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
    public async Task A_failure_that_stays_is_reported_once_and_given_up()
    {
        _phone.OnScan = () => throw new InvalidOperationException("cable");

        await Look(Ready, Ready, Ready, Ready, Ready);

        Assert.Equal(["Phone: import incomplete - cable"], _results);
        Assert.False(_gate.IsBusy);
        Assert.False(_importer.IsImporting);
    }

    [Fact]
    public async Task An_import_of_another_program_is_waited_for_without_giving_up()
    {
        var walks = 0;
        _phone.OnScan = () => walks++;
        _importer.Progress += _ => walks++;
        using (new FileImportLedger(_settings.LedgerPath).Open()) await Look(Ready, Ready, Ready, Ready, Ready);
        Assert.Equal(0, walks);
        Assert.Empty(_results);

        // Somebody else may also start while the phone is walked.
        IDisposable? other = null;
        _phone.OnScan = () => other = new FileImportLedger(_settings.LedgerPath).Open();
        await Look(Ready);
        Assert.Empty(_phone.Copied);
        Assert.Empty(_results);

        other!.Dispose();
        _phone.OnScan = null;
        await Look(Ready);
        Assert.StartsWith("Phone: 2 new file(s) imported", _results.Single());
    }

    [Fact]
    public async Task What_a_locked_phone_left_out_is_fetched_at_the_next_look()
    {
        _phone.Unread = 1;
        _phone.Broken = "c.JPG";
        await Look(Ready);
        Assert.Equal("Phone: 1 new file(s) imported so far, trying again: 1 folder(s) could not be read", _results.Single());

        _phone.Unread = 0;
        await Look(Ready);
        Assert.Single(_results); // nothing new and still not complete: nothing to tell yet

        _phone.Broken = null;
        await Look(Ready, Ready);
        Assert.Equal(["a.HEIC", "c.JPG"], _phone.Copied);
        Assert.Equal(2, _results.Count);
    }

    [Fact]
    public async Task A_phone_that_keeps_locking_is_not_given_up()
    {
        _phone.Unread = 1;
        _phone.Broken = "a.HEIC";
        _phone.Library.RemoveAll(i => i.Name != "a.HEIC");
        for (var i = 0; i < 5; i++) await Look(Ready, Locked);
        Assert.Empty(_results);

        (_phone.Unread, _phone.Broken) = (0, null);
        await Look(Ready);
        Assert.Single(_phone.Copied, "a.HEIC");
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
    public async Task Stopped_during_the_last_copy_it_does_not_start_again()
    {
        _phone.Unread = 1;
        _phone.Library.RemoveAll(i => i.Name != "a.HEIC");
        _importer.Progress += stage => { if (stage?.Contains("(1/1)") == true) _importer.Cancel(); };

        await Look(Ready, Ready);

        Assert.Equal(["Phone: import stopped"], _results);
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
