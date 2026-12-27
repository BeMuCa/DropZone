using System.Diagnostics;
using System.IO;
using DropZone.Core;
using DropZone.LocalSend;

namespace DropZone.App.Tests;

public sealed class FilingTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("dropzone-filing-").FullName;
    readonly Settings _settings;
    readonly TransferHistory _history;
    readonly Clock _clock = new();
    readonly ReceivedFiler _filer;
    int _count;

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public FilingTests()
    {
        _settings = new Settings { RootFolder = _root };
        _history = new TransferHistory(_settings.HistoryPath);
        _filer = new ReceivedFiler(_settings, _history, _clock);
    }

    public void Dispose()
    {
        foreach (var link in _links) Directory.Delete(link); // deleting recursively stumbles over them
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    bool _breaksOff;

    TransferEntry Receive(params string[] names) => ReceiveFrom("phone", true, names);

    TransferEntry ReceiveFrom(string device, bool verified, params string[] names)
    {
        _clock.Now += TimeSpan.FromSeconds(1);
        var folder = Path.Combine(_settings.ReceivedFolder, $"2026-01-01 12-00-{_count++:00} {device}");
        var sender = new DeviceInfo { Alias = device, DeviceType = "mobile", Fingerprint = $"print-{device}" };
        var files = names.Select(name =>
        {
            var path = SafeFileName.ResolveInside(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
            return new ReceivedFile(new FileDto { Id = name, FileName = name, Size = 1 }, path, "s", sender, verified);
        }).ToList();

        _filer.Take(new CompletedTransfer("s", sender, files, folder, verified, _breaksOff));
        return Newest;
    }

    TransferEntry Newest => new TransferHistory(_settings.HistoryPath).Entries[0];
    string In(params string[] parts) => Path.Combine([_settings.ReceivedFolder, .. parts]);
    static FilingRule Rule(string name, string extension, string sender, string folder) =>
        new() { Name = name, Extension = extension, Sender = sender, Folder = folder };

    [Theory]
    [InlineData("INV-7.pdf", "phone", "Invoices")]
    [InlineData("inv-7.PDF", "phone", "Invoices")]
    [InlineData("Album/INV-7.pdf", "phone", "Invoices")]
    [InlineData("my INV-7.pdf", "phone", "Documents")]
    [InlineData("Mietvertrag 2026.docx", "phone", "Contracts")]
    [InlineData("INV-7.txt", "PHONE ", "Phone")]
    [InlineData("INV-7.txt", "laptop", null)]
    [InlineData("pdf", "laptop", null)]
    public void The_first_rule_whose_filled_in_fields_all_match_wins(string file, string sender, string? expected)
    {
        FilingRule[] rules =
        [
            Rule("", "", "", "Everything"), Rule("*", "", "", ""),
            Rule("INV-*", "pdf", "", "Invoices"), Rule("vertrag", "", "", "Contracts"),
            Rule("", ".pdf", "", " Documents "), Rule("", "", "phone", "Phone")
        ];

        Assert.Equal(expected, FilingRule.FolderFor(rules, file, sender));
    }

    [Theory]
    [InlineData("Invoices", true)]
    [InlineData("Invoices/2026", true)]
    [InlineData(@"Verträge\Miete 1.2", true)]
    [InlineData("console", true)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("a/../..", false)]
    [InlineData("...", false)]
    [InlineData("a.", false)]
    [InlineData("a /b", false)]
    [InlineData("/etc", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData(@"C:\Windows", false)]
    [InlineData("C:", false)]
    [InlineData("a:b", false)]
    [InlineData("NUL", false)]
    [InlineData("com1.txt", false)]
    [InlineData("a/con", false)]
    [InlineData("a//b", false)]
    [InlineData("a\0b", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(null, false)]
    public void Only_plain_folder_names_below_the_root_are_used(string? name, bool expected)
    {
        Assert.Equal(expected, SafeFolder.TryResolve(_root, name, out var path));
        if (expected) Assert.StartsWith(_root + Path.DirectorySeparatorChar, path);
    }

    [Fact]
    public void An_endless_name_is_refused() =>
        Assert.False(SafeFolder.TryResolve(_root, new string('a', 5000), out _));

    [Fact]
    public void Both_ways_to_write_an_umlaut_name_the_same_folder()
    {
        Assert.True(SafeFolder.TryResolve(_root, "Vertra\u0308ge", out var path));
        Assert.Equal(Path.Combine(_root, "Vertr\u00e4ge"), path);
    }

    [Fact]
    public void A_name_that_is_no_proper_text_is_refused() =>
        Assert.False(SafeFolder.TryResolve(_root, "\uD800", out _));

    readonly List<string> _links = [];

    /// <summary>A junction rather than a symlink, which needs administrator rights.</summary>
    void Link(string from, string to)
    {
        _links.Add(from);
        using var made = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{from}\" \"{to}\"")
        {
            CreateNoWindow = true, RedirectStandardOutput = true
        })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    [Fact]
    public void Nothing_is_filed_through_a_link_that_leads_out()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        Directory.CreateDirectory(In("Real"));
        Link(In("Out"), outside);
        Link(In("Real", "Album"), outside);
        _settings.FilingRules = [Rule("", "pdf", "", "Out")];

        Receive("a.pdf", "Album/b.jpg");
        Assert.Contains("cannot be used", _filer.FileFor("print-phone", "Out"));
        Assert.Contains("cannot be used", _filer.FileFor("print-phone", "Out/2026"));
        Assert.Equal("1 of 2 file(s) moved to Real", _filer.FileFor("print-phone", "Real"));

        Assert.All(Newest.Files, f => Assert.True(File.Exists(f.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public void Received_itself_may_be_a_link()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        Link(_settings.ReceivedFolder, elsewhere);
        Receive("a.pdf");

        Assert.Equal("1 file(s) moved to Invoices", _filer.FileFor("print-phone", "Invoices"));
        Assert.True(File.Exists(Path.Combine(elsewhere, "Invoices", "a.pdf")));
    }

    [Theory]
    [InlineData("folder Invoices", "Invoices")]
    [InlineData(" Folder  Two words ", "Two words")]
    [InlineData("folder", null)]
    [InlineData("folders are nice", null)]
    [InlineData("folder a\nand more", null)]
    [InlineData("a folder b", null)]
    public void Reads_the_folder_message(string message, string? expected)
    {
        Assert.Equal(expected is not null, FolderCommand.TryParse(message, out var folder));
        Assert.Equal(expected ?? "", folder);
    }

    [Fact]
    public void Both_ways_to_write_an_umlaut_are_the_same() =>
        Assert.Equal("Contracts", FilingRule.FolderFor(
            [Rule("Vertr\u00e4ge", "", "", "Contracts")], "Vertra\u0308ge.pdf", "phone"));

    [Theory]
    [InlineData("\uFFFE.pdf")]
    [InlineData("\uD800.pdf")]
    public void A_name_that_is_no_proper_text_can_still_be_filed(string name) =>
        Assert.Equal("Documents", FilingRule.FolderFor([Rule("", "pdf", "", "Documents")], name, "phone"));

    [Fact]
    public void Rules_file_each_file_and_the_history_knows_where()
    {
        _settings.FilingRules = [Rule("", "pdf", "", "Documents")];

        var one = Receive("a.pdf");
        Assert.Equal(In("Documents"), one.Folder);
        Assert.Equal(In("Documents", "a.pdf"), one.Files[0].Path);
        Assert.Equal("a.pdf", File.ReadAllText(one.Files[0].Path));
        Assert.Single(Directory.GetDirectories(_settings.ReceivedFolder));
    }

    [Fact]
    public void A_mixed_transfer_leaves_the_rest_in_the_dated_folder()
    {
        _settings.FilingRules = [Rule("", "pdf", "", "Documents")];

        var entry = Receive("a.pdf", "b.jpg", "Album/c.pdf");

        Assert.Equal(_settings.ReceivedFolder, entry.Folder);
        Assert.True(File.Exists(In("Documents", "Album", "c.pdf")));
        Assert.All(entry.Files, f => Assert.True(File.Exists(f.Path)));
        Assert.Contains("2026-01-01 12-00-00 phone", entry.Files[1].Path);
    }

    [Fact]
    public void Without_a_match_everything_stays_as_it_was()
    {
        _settings.FilingRules = [Rule("", "pdf", "", @"..\..\out")];

        var entry = Receive("a.pdf", "Album/b.jpg");

        Assert.Equal(In("2026-01-01 12-00-00 phone"), entry.Folder);
        Assert.All(entry.Files, f => Assert.True(File.Exists(f.Path)));
    }

    [Fact]
    public void Equal_names_never_overwrite()
    {
        _settings.FilingRules = [Rule("", "pdf", "", "Documents")];
        Receive("a.pdf");

        Assert.Equal(In("Documents", "a (2).pdf"), Receive("a.pdf").Files[0].Path);
    }

    [Fact]
    public void A_message_moves_the_last_transfer_and_can_be_corrected()
    {
        _settings.FilingRules = [Rule("", "pdf", "", "Documents")];
        Receive("a.pdf", "Album/b.jpg");
        _clock.Now += TimeSpan.FromMinutes(10);

        Assert.Equal("2 file(s) moved to Invoices", _filer.FileFor("print-phone", "Invoices"));
        Assert.Equal(In("Invoices"), Newest.Folder);
        Assert.True(File.Exists(In("Invoices", "Album", "b.jpg")));

        Assert.Equal("2 file(s) moved to Contracts/2026", _filer.FileFor("print-phone", "Contracts/2026"));
        Assert.Equal(In("Contracts", "2026"), Newest.Folder);
        Assert.False(Directory.Exists(In("2026-01-01 12-00-00 phone")));
        Assert.Single(_history.Entries);
    }

    [Fact]
    public void Folders_of_the_user_stay_even_when_empty()
    {
        _settings.FilingRules = [Rule("", "pdf", "", "Documents")];
        Directory.CreateDirectory(In("Documents", "2027"));
        Receive("a.pdf");

        _filer.FileFor("print-phone", "Contracts");

        Assert.True(Directory.Exists(In("Documents", "2027")));
    }

    [Fact]
    public void A_file_that_is_there_already_keeps_its_name()
    {
        _settings.FilingRules = [Rule("", "pdf", "", "Documents")];
        Receive("a.pdf");
        Receive("a.pdf");

        Assert.Equal("1 file(s) moved to Documents", _filer.FileFor("print-phone", "Documents"));
        Assert.Equal(In("Documents", "a (2).pdf"), Newest.Files[0].Path);
    }

    [Fact]
    public void A_transfer_that_broke_off_is_not_the_one_a_message_means()
    {
        Assert.StartsWith("your next transfer", _filer.FileFor("print-phone", "Invoices"));

        _breaksOff = true;
        Receive("half.pdf");
        _breaksOff = false;
        Assert.Contains("12-00-00", Newest.Folder);

        Assert.Equal(In("Invoices"), Receive("half.pdf").Folder);
    }

    ReceiveSession Starts(string device, bool verified = true, string id = "s") => new(
        id, "", new DeviceInfo { Alias = device, Fingerprint = $"print-{device}" },
        new Dictionary<string, FileDto>(), new Dictionary<string, string>(), verified);

    [Fact]
    public void During_a_transfer_a_message_means_that_one()
    {
        var before = Receive("before.pdf");
        _filer.Started(Starts("phone"));

        Assert.Equal("the transfer that is still arriving goes to Invoices", _filer.FileFor("print-phone", "Invoices"));
        Assert.True(File.Exists(before.Files[0].Path));
        Assert.Equal(In("Invoices"), Receive("during.pdf").Folder);

        Assert.Equal("1 file(s) moved to Contracts", _filer.FileFor("print-phone", "Contracts"));
        Assert.True(File.Exists(In("Contracts", "during.pdf")));
        Assert.True(File.Exists(before.Files[0].Path));
    }

    [Fact]
    public void Only_a_proven_transfer_of_the_same_device_that_still_runs_is_meant()
    {
        Receive("before.pdf");
        _filer.Started(Starts("laptop"));
        _filer.Started(Starts("phone", verified: false));
        Assert.StartsWith("1 file(s) moved", _filer.FileFor("print-phone", "One"));

        _filer.Started(Starts("phone"));
        _breaksOff = true;
        Receive(); // cancelled before anything arrived
        Assert.StartsWith("1 file(s) moved", _filer.FileFor("print-phone", "Two"));

        _filer.Started(Starts("phone"));
        _filer.ReceiverStopped();
        Assert.StartsWith("1 file(s) moved", _filer.FileFor("print-phone", "Three"));

        // The end of an earlier transfer may be noticed only after the next one has started.
        _filer.Started(Starts("phone", id: "newer"));
        Receive("half.pdf");
        Assert.StartsWith("the transfer that is still", _filer.FileFor("print-phone", "Four"));
        Assert.Single(Newest.Files);
        Assert.False(Directory.Exists(In("Four")));
    }

    [Fact]
    public void Without_a_recent_transfer_the_next_one_goes_there_once()
    {
        Receive("old.pdf");
        _clock.Now += TimeSpan.FromMinutes(11);

        Assert.Equal("your next transfer goes to Invoices", _filer.FileFor("print-phone", "Invoices"));
        ReceiveFrom("laptop", true, "other.pdf");
        ReceiveFrom("phone", false, "claimed.pdf");
        Assert.False(Directory.Exists(In("Invoices")));

        Receive("new.pdf");
        Receive("later.pdf");
        Assert.Equal([In("Invoices", "new.pdf")], Directory.GetFiles(In("Invoices")));
    }

    [Fact]
    public void An_unproven_sender_is_not_what_the_message_means()
    {
        ReceiveFrom("phone", false, "claimed.pdf");

        Assert.StartsWith("your next transfer", _filer.FileFor("print-phone", "Invoices"));
    }

    [Fact]
    public void A_bad_name_changes_nothing()
    {
        Receive("a.pdf");

        Assert.Contains("cannot be used", _filer.FileFor("print-phone", "../x"));
        Assert.True(File.Exists(Newest.Files[0].Path));
        Assert.Contains("12-00-00", Newest.Folder);
    }

    [Fact]
    public void A_folder_that_cannot_be_made_leaves_the_files_alone()
    {
        Receive("a.pdf");
        File.WriteAllText(In("Taken"), "a file");

        Assert.Equal("0 of 1 file(s) moved to Taken", _filer.FileFor("print-phone", "Taken"));
        Assert.True(File.Exists(Newest.Files[0].Path));
    }

    [Fact]
    public void Rules_survive_being_saved()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Settings { FilingRules = [Rule("a", "b", "c", "d")] });

        Assert.Equal("d", System.Text.Json.JsonSerializer.Deserialize<Settings>(json)!.FilingRules.Single().Folder);
    }
}
