using System.IO;
using DropZone.Core;
using DropZone.LocalSend;

namespace DropZone.App;

/// <summary>
/// Moves finished transfers out of their dated folder: to where the sender asked for them, else to
/// the folder of the first matching rule. Whatever cannot be moved stays where it arrived.
/// </summary>
public sealed class ReceivedFiler(Settings settings, TransferHistory history, TimeProvider? time = null)
{
    static readonly TimeSpan LastTransferCounts = TimeSpan.FromMinutes(10);

    /// <summary>A received file and its place inside the transfer, which survives every move.</summary>
    sealed record Item(TransferFile File, string InTransfer);

    sealed record Last(TransferEntry Entry, IReadOnlyList<Item> Items, string ArrivedIn, DateTimeOffset Arrived);

    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly Lock _gate = new();
    readonly Dictionary<string, Last> _last = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _next = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The session arriving now, by fingerprint. While it runs, a message means this one.</summary>
    readonly Dictionary<string, string> _running = new(StringComparer.OrdinalIgnoreCase);

    public void Started(ReceiveSession session)
    {
        if (!session.SenderVerified) return;
        lock (_gate) _running[session.Sender.Fingerprint] = session.SessionId;
    }

    /// <summary>A receiver that was switched off drops whatever was still arriving.</summary>
    public void ReceiverStopped()
    {
        lock (_gate) _running.Clear();
    }

    /// <summary>Files a transfer that just finished and records it.</summary>
    /// <param name="into">The folder that came with the transfer itself.</param>
    /// <returns>Null when nothing arrived.</returns>
    public TransferEntry? Take(CompletedTransfer transfer, string? into = null)
    {
        lock (_gate)
        {
            if (transfer.SenderVerified && _running.GetValueOrDefault(transfer.Sender.Fingerprint) == transfer.SessionId)
                _running.Remove(transfer.Sender.Fingerprint);
            if (transfer.Files.Count == 0) return null;

            // Without a certificate the fingerprint is only a claim, so nothing may hang on it.
            // What broke off is only noticed when the next transfer starts, which is the one that was meant.
            var sender = transfer is { SenderVerified: true, Interrupted: false } ? transfer.Sender.Fingerprint : null;
            var asked = into ?? (sender is not null && _next.Remove(sender, out var folder) ? folder : null);
            var rules = settings.FilingRules;

            var items = transfer.Files.Select(f =>
            {
                var item = new Item(
                    new TransferFile(f.File.FileName, f.SavedPath, f.File.Size),
                    Path.GetRelativePath(transfer.Folder, f.SavedPath));

                return (asked ?? FilingRule.FolderFor(rules, f.File.FileName, transfer.Sender.Alias)) is { } target
                    ? Move(item, target)
                    : item;
            }).ToList();

            RemoveEmptyFolders(transfer.Folder);

            var entry = new TransferEntry
            {
                Direction = TransferDirection.Received,
                PeerAlias = transfer.Sender.Alias,
                PeerKind = PeerKindMapper.From(transfer.Sender.DeviceType),
                When = _time.GetLocalNow().DateTime,
                Folder = transfer.Folder,
                Files = items.Select(i => i.File).ToList()
            };
            if (items.Any(i => !IsBelow(i.File.Path, transfer.Folder))) entry = Located(entry, items);

            history.Add(entry);
            if (sender is not null) _last[sender] = new Last(entry, items, transfer.Folder, _time.GetUtcNow());
            return entry;
        }
    }

    /// <summary>Carries out "folder Invoices" from a paired device and returns the answer for it.</summary>
    public string FileFor(string fingerprint, string folderName)
    {
        if (!SafeFolder.TryResolve(settings.ReceivedFolder, folderName, out var target))
            return $"\"{folderName}\" cannot be used as a folder name";

        lock (_gate)
        {
            var arriving = _running.ContainsKey(fingerprint);
            if (!arriving && _last.TryGetValue(fingerprint, out var last) &&
                _time.GetUtcNow() - last.Arrived <= LastTransferCounts &&
                last.Items.Any(i => File.Exists(i.File.Path)))
            {
                var items = last.Items.Select(i => Move(i, folderName)).ToList();
                RemoveEmptyFolders(last.ArrivedIn);

                var entry = Located(last.Entry, items);
                history.Update(entry);
                _last[fingerprint] = last with { Entry = entry, Items = items };

                var moved = items.Count(i => IsBelow(i.File.Path, target));
                return moved == items.Count
                    ? $"{moved} file(s) moved to {folderName}"
                    : $"{moved} of {items.Count} file(s) moved to {folderName}";
            }

            _next[fingerprint] = folderName;
            return arriving
                ? $"the transfer that is still arriving goes to {folderName}"
                : $"your next transfer goes to {folderName}";
        }
    }

    Item Move(Item item, string folderName)
    {
        if (!SafeFolder.TryResolve(settings.ReceivedFolder, folderName, out var folder)) return item;

        var wanted = Path.Combine(folder, item.InTransfer);
        var isThere = Path.GetDirectoryName(wanted)!.Equals(
            Path.GetDirectoryName(item.File.Path), StringComparison.OrdinalIgnoreCase);
        if (isThere || !File.Exists(item.File.Path)) return item;

        // A subfolder of the transfer can run into a link just as the folder name can.
        if (SafeFolder.PassesLink(settings.ReceivedFolder, Path.GetDirectoryName(wanted)!)) return item;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(wanted)!);
            var target = SafeFileName.Deduplicate(wanted);
            File.Move(item.File.Path, target);
            return item with { File = item.File with { Path = target } };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return item;
        }
    }

    /// <summary>Folder is what a click opens: the one place all files share.</summary>
    TransferEntry Located(TransferEntry entry, IReadOnlyList<Item> items)
    {
        var folders = items.Select(i => Path.GetDirectoryName(i.File.Path)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var shared = folders[0];
        while (!folders.All(f => f.Equals(shared, StringComparison.OrdinalIgnoreCase) || IsBelow(f, shared)))
            shared = Path.GetDirectoryName(shared)!;

        return entry with { Folder = shared, Files = items.Select(i => i.File).ToList() };
    }

    static bool IsBelow(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>For the dated folder only: an empty folder anywhere else may be there on purpose.</summary>
    static void RemoveEmptyFolders(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var sub in Directory.GetDirectories(folder)) RemoveEmptyFolders(sub);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind is untidy, not wrong.
        }
    }
}
