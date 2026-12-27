using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DropZone.App;

/// <summary>What the clipboard holds, in the one form it is sent in: files, else text, else an image as PNG.</summary>
public sealed record ClipboardContent(IReadOnlyList<string> Files, string? Text = null, byte[]? Png = null)
{
    /// <summary>
    /// Null when there is nothing that can be sent. Text goes before an image because Office puts a
    /// picture of the copied text next to it.
    /// </summary>
    public static ClipboardContent? From(IDataObject? data)
    {
        if (data is null) return null;

        if (data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) return new ClipboardContent(files);
        if (data.GetData(DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
            return new ClipboardContent([], text);

        // Browsers and screenshot tools offer the PNG itself, which keeps the transparency.
        if (data.GetData("PNG") is MemoryStream { Length: > 0 } png) return new ClipboardContent([], Png: png.ToArray());
        if (data.GetData(DataFormats.Bitmap) is not BitmapSource image) return null;

        // Plain bitmaps often carry an alpha channel that is all zero, which would come out invisible.
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0)));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        return new ClipboardContent([], Png: encoded.ToArray());
    }
}
