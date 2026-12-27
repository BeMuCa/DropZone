using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using DropZone.Core;
using DropZone.LocalSend;
using DropZone.Mtp;

namespace DropZone.App;

public abstract class Notifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Human
{
    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} B"
    };

    public static string When(DateTime when)
    {
        var age = DateTime.Now - when;
        return age switch
        {
            { TotalMinutes: < 1 } => "just now",
            { TotalHours: < 1 } => $"{(int)age.TotalMinutes} min ago",
            { TotalDays: < 1 } => $"{(int)age.TotalHours} h ago",
            { TotalDays: < 7 } => $"{(int)age.TotalDays} d ago",
            _ => when.ToString("d MMM yyyy")
        };
    }
}

public sealed class PeerRow(Peer peer)
{
    public Peer Peer { get; } = peer;
    public string Display => $"{Peer.Alias}  ({Peer.Address})";
}

public sealed class HistoryRow(TransferEntry entry)
{
    public TransferEntry Entry { get; } = entry;
    public string Glyph => PeerKindMapper.Glyph(Entry.PeerKind);
    public string Summary => Entry.Summary;
    public string Detail => $"{Entry.PeerAlias} · {Entry.When:d MMM yyyy, HH:mm}{Location}";

    /// <summary>The folder it was filed in; the dated folder a transfer arrives in would only repeat the line.</summary>
    string Location =>
        Entry is { Direction: TransferDirection.Received, Folder: { } folder } &&
        Path.GetFileName(folder) is var name && !Regex.IsMatch(name, @"^\d{4}-\d\d-\d\d \d\d-\d\d-\d\d ")
            ? $" · in {name}"
            : "";
    public string SizeText => IsText ? "" : Human.Bytes(Entry.TotalBytes);
    public bool IsText => Entry.Text is not null;

    /// <summary>What is behind "12 files": the first few names. Blank when the summary says it all.</summary>
    public string Contents => Entry.Files.Count < 2
        ? ""
        : string.Join(", ", Entry.Files.Take(3).Select(f => f.FileName)) +
          (Entry.Files.Count > 3 ? $" +{Entry.Files.Count - 3} more" : "");

    /// <summary>Every file with its size, for the tooltip.</summary>
    public string FullList => IsText
        ? Entry.Text!
        : string.Join("\n", Entry.Files.Take(40).Select(f => $"{f.FileName}  ({Human.Bytes(f.Size)})")) +
          (Entry.Files.Count > 40 ? $"\n+{Entry.Files.Count - 40} more" : "") +
          (Entry.Folder is { } folder ? $"\n\n{folder}" : "");
}

public sealed class MediaRow(MtpItem item, ThumbnailLoader thumbnails) : Notifier
{
    bool _selected;
    bool _asked;
    ImageSource? _thumbnail;

    /// <summary>
    /// Asked for by the first read. The list builds only the rows on screen, so only those read it.
    /// </summary>
    public ImageSource? Thumbnail
    {
        get
        {
            if (!_asked)
            {
                _asked = true;
                thumbnails.Request(Item, Show, Drop);
            }

            return _thumbnail;
        }
    }

    /// <summary>The next read asks again. A row that is on screen reads as soon as its picture is gone.</summary>
    void Drop()
    {
        var shown = _thumbnail is not null;
        _thumbnail = null;
        _asked = false;
        if (shown) Raise(nameof(Thumbnail));
    }

    void Show(byte[]? picture)
    {
        if (picture is null) return;

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 80;
            image.StreamSource = new MemoryStream(picture);
            image.EndInit();
            image.Freeze();
            _thumbnail = image;
        }
        catch (Exception)
        {
            return; // not a picture; what the decoder throws for that depends on where it gives up
        }

        Raise(nameof(Thumbnail));
    }

    public MtpItem Item { get; } = item;
    public string Name => Item.Name;

    /// <summary>Blank until the file is imported — sizes are not read during a scan.</summary>
    public string SizeText => Item.Size > 0 ? Human.Bytes(Item.Size) : "";

    public string DateText => Item.Modified?.ToString("MMM yyyy") ?? "";

    public bool Selected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }
}

/// <summary>An entry of the month filter; no month means no limit.</summary>
public sealed record MonthChoice(DateTime? Month)
{
    public string Label => Month?.ToString("MMM yyyy") ?? "Any";

    /// <summary>"Any" and every month the list holds, newest first.</summary>
    public static List<MonthChoice> For(IEnumerable<MediaRow> rows) =>
    [
        new(Month: null),
        .. rows.Select(r => r.Item.Modified).OfType<DateTime>()
            .Select(d => new DateTime(d.Year, d.Month, 1)).Distinct().OrderDescending()
            .Select(d => new MonthChoice(d))
    ];
}

public sealed class ScriptRow(ScriptInfo info, ScriptRegistry registry) : Notifier
{
    bool _remoteEnabled = info.RemoteEnabled;
    string _arguments = "";

    public ScriptInfo Info { get; } = info;

    public bool RemoteEnabled
    {
        get => _remoteEnabled;
        set => Set(ref _remoteEnabled, value);
    }

    /// <summary>Parameter typed in the UI and passed on the next manual run.</summary>
    public string Arguments
    {
        get => _arguments;
        set
        {
            Set(ref _arguments, value);
            Raise(nameof(CallHint));
            Raise(nameof(CommandLine));
        }
    }

    /// <summary>Exactly what to send from the phone, so nobody has to open the file to find out.</summary>
    public string CallHint => string.IsNullOrWhiteSpace(_arguments)
        ? Info.HowToCall
        : $"{Info.HowToCall} {_arguments.Trim()}";

    /// <summary>The resolved command line, so a wrong interpreter is visible before it fails.</summary>
    public string CommandLine =>
        registry.CommandLineFor(Info, string.IsNullOrWhiteSpace(_arguments) ? null : _arguments);
}

/// <summary>One line under "Last runs". Refresh re-reads a run that is still going.</summary>
public sealed class RunRow(ScriptRun run) : Notifier
{
    public ScriptRun Run { get; } = run;

    public string Title => Run.Arguments is null ? Run.Script.DisplayName : $"{Run.Script.DisplayName} {Run.Arguments}";

    public string Detail
    {
        get
        {
            var seconds = (int)((Run.Ended ?? DateTime.Now) - Run.Started).TotalSeconds;
            return $"{Run.Status} · {Run.Started:HH:mm:ss} · {seconds} s";
        }
    }

    public string Output => Run.Output is { Length: > 0 } text ? text : "(no output)";

    public bool IsRunning => Run.IsRunning;

    /// <summary>What the row last showed; it still has to be refreshed once after its run ended.</summary>
    public bool ShownRunning { get; private set; } = true;

    public void Refresh()
    {
        ShownRunning = IsRunning;
        Raise(nameof(Detail));
        Raise(nameof(Output));
        Raise(nameof(IsRunning));
    }
}

/// <summary>One editable extension-to-interpreter mapping.</summary>
public sealed class InterpreterRow(string extension, string command, Action<string, string> onChanged) : Notifier
{
    string _command = command;

    public string Extension { get; } = extension;

    public string Command
    {
        get => _command;
        set
        {
            Set(ref _command, value);
            onChanged(Extension, value);
        }
    }
}
