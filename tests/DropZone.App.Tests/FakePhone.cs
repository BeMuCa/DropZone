using System.Collections.Concurrent;
using System.IO;
using DropZone.Mtp;

namespace DropZone.App.Tests;

sealed class FakePhone : IPhoneSource
{
    public ConcurrentQueue<string> Asked { get; } = new();
    public ConcurrentQueue<string> Copied { get; } = new();
    public List<MtpItem> Library { get; } = [];
    public PhoneStatus Now { get; set; } = new(true, true, "Fake iPhone");
    public int Unread { get; set; }

    /// <summary>The name of a file that cannot be copied.</summary>
    public string? Broken { get; set; }
    public Action? OnScan { get; set; }
    public byte[]? Picture { get; set; }

    public PhoneStatus Status() => Now;

    public void Scan(Action<MtpItem> onItem, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        OnScan?.Invoke();
        foreach (var item in Library)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onItem(item);
        }

        if (Now.Connected) progress?.Report(new ScanProgress("done", 1, 1, Library.Count, Unread));
    }

    public void CopyTo(MtpItem item, string destinationFile, CancellationToken cancellationToken = default)
    {
        if (item.Name == Broken) throw new IOException("locked");
        Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
        File.WriteAllText(destinationFile, item.Path);
        Copied.Enqueue(item.Name);
    }

    public byte[]? Thumbnail(MtpItem item)
    {
        Asked.Enqueue(item.Path);
        return Picture;
    }
}
