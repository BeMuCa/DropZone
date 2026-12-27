using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DropZone.Core;
using DropZone.LocalSend;

namespace DropZone.App.Tests;

/// <summary>None of these touch the real clipboard: a DataObject is what it hands out.</summary>
public class ClipboardTests
{
    static BitmapSource Picture() =>
        BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 255, 0, 0, 255, 0, 0 }, 8);

    [Fact]
    public void Files_go_before_text_and_text_before_an_image() => PopupWindowSmokeTests.OnStaThread(() =>
    {
        var data = new DataObject();
        Assert.Null(ClipboardContent.From(data));

        data.SetImage(Picture());
        Assert.NotNull(ClipboardContent.From(data)!.Png);

        data.SetText("words");
        Assert.Equal("words", ClipboardContent.From(data)!.Text);

        data.SetFileDropList(new StringCollection { @"C:\a.pdf" });
        Assert.Equal([@"C:\a.pdf"], ClipboardContent.From(data)!.Files);
        return true;
    });

    [Fact]
    public void A_bitmap_without_alpha_values_becomes_a_visible_png() => PopupWindowSmokeTests.OnStaThread(() =>
    {
        var data = new DataObject();
        data.SetImage(Picture());

        var png = BitmapFrame.Create(new MemoryStream(ClipboardContent.From(data)!.Png!));
        var pixels = new byte[8];
        new FormatConvertedBitmap(png, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, 8, 0);

        Assert.Equal([0, 0, 255, 255, 0, 255, 0, 255], pixels);
        return true;
    });

    [Fact]
    public void A_hotkey_that_is_taken_or_wrong_is_reported_and_the_old_one_stays() => PopupWindowSmokeTests.OnStaThread(() =>
    {
        const string first = "Ctrl+Alt+Shift+F23", second = "Ctrl+Alt+Shift+F24";
        using var mine = new GlobalHotkey();
        using var other = new GlobalHotkey();
        Assert.Null(mine.Set(first));
        Assert.Null(other.Set(second));

        Assert.Contains("already taken", mine.Set(second));
        Assert.Contains("is not a hotkey", mine.Set("V"));
        Assert.Contains("is not a hotkey", mine.Set("Ctrl+"));
        Assert.Contains("already taken", other.Set(first));

        Assert.Null(mine.Set(""));
        Assert.Null(other.Set(first));
        return true;
    });

    [Fact]
    public void An_encrypted_device_is_not_mistaken_for_one_that_only_claims_its_fingerprint()
    {
        var wanted = new LastRecipient("AB12", "phone", "https");

        Assert.True(TransferService.IsSame(new Peer("renamed", "ab12", IPAddress.Loopback, 1, "https"), wanted));
        Assert.False(TransferService.IsSame(new Peer("phone", "AB12", IPAddress.Loopback, 1, "http"), wanted));
        Assert.False(TransferService.IsSame(new Peer("phone", "CD34", IPAddress.Loopback, 1, "https"), wanted));
    }
}
