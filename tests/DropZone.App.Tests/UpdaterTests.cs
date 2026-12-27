using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace DropZone.App.Tests;

public class UpdaterTests
{
    sealed class FakeGitHub(HttpStatusCode status, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
    }

    static Updater Answering(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new HttpClient(new FakeGitHub(status, System.Text.Encoding.UTF8.GetBytes(json))));

    static string Release(string tag, string digest = "\"sha256:ab12\"") => $$"""
        {"tag_name":"{{tag}}","assets":[
          {"name":"Source.zip","browser_download_url":"https://example.com/other","digest":null},
          {"name":"DropZone-win-x64.zip","browser_download_url":"https://example.com/it","digest":{{digest}}}]}
        """;

    [Theory]
    [InlineData("v1.2.0", "1.1.9", true)]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("v1.2", "1.2.0", false)]
    [InlineData("v1.2.0", "1.2.0", false)]
    [InlineData("v1.2.0", "2.0.0", false)]
    public async Task Only_a_newer_release_is_offered(string tag, string current, bool offered)
    {
        var release = await Answering(Release(tag)).FindNewerAsync(Version.Parse(current));

        Assert.Equal(offered, release is not null);
        if (release is null) return;
        Assert.Equal("https://example.com/it", release.Download.ToString());
        Assert.Equal("ab12", release.Sha256);
    }

    [Fact]
    public async Task No_release_yet_is_not_an_error() =>
        Assert.Null(await Answering("{}", HttpStatusCode.NotFound).FindNewerAsync(new Version(1, 0, 0)));

    [Fact]
    public async Task A_release_without_a_checksum_is_refused() =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Answering(Release("v2.0.0", "null")).FindNewerAsync(new Version(1, 0, 0)));

    [Fact]
    public async Task A_download_is_unpacked_only_with_the_right_checksum()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        await using (var entry = new StreamWriter(zip.CreateEntry("install.ps1").Open()))
            await entry.WriteAsync("hello");
        var bytes = buffer.ToArray();
        var updater = new Updater(new HttpClient(new FakeGitHub(HttpStatusCode.OK, bytes)));
        var uri = new Uri("https://example.com/it");

        var folder = await updater.DownloadAsync(new Release(new Version(2, 0, 0), uri, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
        try
        {
            Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(folder, "install.ps1")));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(new Release(new Version(2, 0, 0), uri, new string('0', 64))));
    }
}
