using System.Security.Cryptography;

namespace DropZone.Mtp;

public sealed record ImportProgress(string Stage, int Done, int Total, long BytesDone, long BytesTotal)
{
    /// <summary>
    /// Sizes are unknown until a file is actually pulled — asking the phone for them up front
    /// costs a round-trip each — so fall back to counting files.
    /// </summary>
    public double Fraction => BytesTotal > 0
        ? (double)BytesDone / BytesTotal
        : Total == 0 ? 0 : (double)Done / Total;
}

public sealed record ImportResult(int Copied, int Skipped, int Failed, long BytesCopied, IReadOnlyList<string> Errors);

/// <summary>Runs a full import: enumerate the phone, plan, copy, and remember what was taken.</summary>
public sealed class PhoneImporter(IPhoneSource source, IImportLedger ledger)
{
    public async Task<ImportResult> ImportAsync(
        string destinationRoot,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var items = await Task.Run(() => source.EnumerateMedia(
            new Progress<ScanProgress>(s => progress?.Report(
                new ImportProgress(s.Stage, s.FoldersDone, s.FoldersTotal, 0, 0))),
            cancellationToken), cancellationToken);

        return await ImportAsync(items, destinationRoot, progress, cancellationToken);
    }

    /// <summary>Imports an explicit selection — used by the gallery, where the user picks first.</summary>
    public async Task<ImportResult> ImportAsync(
        IReadOnlyList<MtpItem> items,
        string destinationRoot,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            using var turn = ledger.Open();
            var plan = ImportPlanner.Plan(items, destinationRoot, ledger.AlreadyImported());

            var copied = 0;
            var failed = 0;
            long bytes = 0;
            var errors = new List<string>();

            try
            {
                foreach (var entry in plan.ToCopy)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        var target = CopyWithoutLosing(entry, cancellationToken);

                        ledger.MarkImported(entry.Item.Path);
                        copied++;
                        SaveSoFar();

                        // Sizes are unknown before the copy — asking the phone costs a round-trip
                        // each — so measure what actually landed on disk.
                        bytes += new FileInfo(target).Length;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"{entry.Item.Name}: {ex.Message}");
                    }

                    progress?.Report(new ImportProgress(
                        $"Copying {entry.Item.Name}", copied + failed, plan.ToCopy.Count, bytes, plan.TotalBytes));
                }
            }
            finally
            {
                // A cancelled import keeps what it already took.
                ledger.Save();
            }

            return new ImportResult(copied, plan.Skipped.Count, failed, bytes, errors);
        }, cancellationToken);
    }

    /// <summary>Quitting ends the process in the middle of a copy; what is saved is not copied again.</summary>
    void SaveSoFar()
    {
        try { ledger.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the last save tells */ }
    }

    /// <summary>
    /// iOS spreads one month over several folders ("202508_a", "202508_b") that all land in the same
    /// place, so a name that is taken may belong to a different photo. The file is only treated as
    /// already there when its content matches; otherwise it gets a name of its own.
    /// </summary>
    string CopyWithoutLosing(PlannedCopy entry, CancellationToken cancellationToken)
    {
        var target = Path.Combine(entry.DestinationFolder, entry.Item.Name);
        if (!File.Exists(target))
        {
            source.CopyTo(entry.Item, target, cancellationToken);
            return target;
        }

        var incoming = target + ".incoming";
        try
        {
            source.CopyTo(entry.Item, incoming, cancellationToken);

            var stem = Path.GetFileNameWithoutExtension(target);
            var extension = Path.GetExtension(target);

            for (var i = 2; File.Exists(target); i++)
            {
                if (SameContent(incoming, target)) return target;
                target = Path.Combine(entry.DestinationFolder, $"{stem} ({i}){extension}");
            }

            File.Move(incoming, target);
            return target;
        }
        finally
        {
            File.Delete(incoming);
        }
    }

    static bool SameContent(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;

        using var first = File.OpenRead(a);
        using var second = File.OpenRead(b);
        return SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
    }
}

/// <summary>Another process imports into the same ledger.</summary>
public sealed class ImportRunningException() : IOException("Another import is running already. Try again when it has finished.");

public interface IImportLedger
{
    /// <summary>
    /// Keeps other imports away from this ledger until disposed and takes in what they recorded, so that
    /// two never copy the same file at once.
    /// </summary>
    /// <exception cref="ImportRunningException">Another import has it open.</exception>
    IDisposable Open();

    IReadOnlyCollection<string> AlreadyImported();
    void MarkImported(string mtpPath);
    void Save();
}

/// <summary>
/// Remembers imported MTP paths in a plain text file so re-imports skip what is already on disk. It only
/// ever appends: the MCP server and the tray app share the file, and a crash loses nothing.
/// </summary>
public sealed class FileImportLedger : IImportLedger
{
    readonly string _path;
    readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _unsaved = [];

    public FileImportLedger(string path)
    {
        _path = path;
        Read();
    }

    void Read()
    {
        if (File.Exists(_path)) _seen.UnionWith(Shared(() => File.ReadAllLines(_path)));
    }

    public IDisposable Open()
    {
        const int sharingViolation = unchecked((int)0x80070020);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        FileStream turn;
        try
        {
            // A file, because Windows lets go of it even when the process that holds it crashes.
            turn = new FileStream(
                _path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when (ex.HResult == sharingViolation)
        {
            throw new ImportRunningException();
        }

        try
        {
            Read();
            return turn;
        }
        catch (Exception)
        {
            turn.Dispose();
            throw;
        }
    }

    public IReadOnlyCollection<string> AlreadyImported() => _seen;

    public void MarkImported(string mtpPath)
    {
        if (_seen.Add(mtpPath)) _unsaved.Add(mtpPath);
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        Shared(() =>
        {
            File.AppendAllLines(_path, _unsaved);
            return true;
        });
        _unsaved.Clear();
    }

    /// <summary>The other program holds the file for a moment only.</summary>
    static T Shared<T>(Func<T> access)
    {
        for (var tries = 0; ; tries++)
        {
            try { return access(); }
            catch (IOException) when (tries < 10) { Thread.Sleep(30); }
        }
    }
}
