using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace DropZone.App;

public sealed record Release(Version Version, Uri Download, string Sha256);

/// <summary>Finds the latest GitHub release, downloads it and hands over to its own installer.</summary>
public sealed class Updater(HttpClient http)
{
    const string Latest = "https://api.github.com/repos/BeMuCa/DropZone/releases/latest";
    const string Asset = "DropZone-win-x64.zip";

    // Runs once this process has ended. The window stays visible, so a failure can be read; DropZone
    // starts again either way. The paths come in as variables, because no quoting is then needed.
    const string Install = """
        Wait-Process -Id $env:DROPZONE_PID -Timeout 30 -ErrorAction SilentlyContinue
        $options = @{ InstallDir = $env:DROPZONE_DIR; Source = $env:DROPZONE_NEW; Quiet = $true; Autostart = $env:DROPZONE_AUTOSTART -eq '1' }
        try { & (Join-Path $env:DROPZONE_NEW 'install.ps1') @options }
        catch { Write-Warning ('The update failed: ' + $_); Read-Host 'Press Enter to go on' }
        Start-Process (Join-Path $env:DROPZONE_DIR 'DropZone.App.exe')
        Remove-Item (Split-Path $env:DROPZONE_NEW) -Recurse -Force
        """;

    /// <summary>0.0.0 for a build that was not made for a release.</summary>
    public static Version Current { get; } = Normalise(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0));

    /// <summary>The latest release if it is newer than <paramref name="current"/>, otherwise null.</summary>
    public async Task<Release?> FindNewerAsync(Version current, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd("DropZone"); // GitHub refuses requests without one
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // no release yet
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v'), out var version))
            throw new InvalidDataException($"The latest release has an unusual version: {tag}");
        version = Normalise(version);
        if (version <= current) return null;

        foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Asset) continue;
            if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } sum && sum.StartsWith("sha256:"))
                return new Release(version, new Uri(asset.GetProperty("browser_download_url").GetString()!), sum["sha256:".Length..]);
        }

        throw new InvalidDataException($"Release {tag} has no {Asset} with a checksum");
    }

    /// <summary>Returns the folder the release was unpacked to.</summary>
    public async Task<string> DownloadAsync(Release release, CancellationToken cancellationToken = default)
    {
        var folder = Directory.CreateTempSubdirectory("dropzone-update-").FullName;
        try
        {
            var zip = Path.Combine(folder, Asset);
            using (var response = await http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(zip);
                await response.Content.CopyToAsync(file, cancellationToken);
            }

            await using (var file = File.OpenRead(zip))
            {
                var sum = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
                if (!sum.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download is damaged: its checksum is not the one GitHub names");
            }

            var unpacked = Path.Combine(folder, "new");
            await ZipFile.ExtractToDirectoryAsync(zip, unpacked, cancellationToken);
            File.Delete(zip);
            return unpacked;
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
    }

    /// <summary>The caller has to quit DropZone right after this.</summary>
    public static void StartInstaller(string unpacked)
    {
        // The installer turns the start with Windows off unless it is told to keep it.
        using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");

        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", Install })
            start.ArgumentList.Add(argument);
        start.Environment["DROPZONE_PID"] = Environment.ProcessId.ToString();
        start.Environment["DROPZONE_DIR"] = AppContext.BaseDirectory.TrimEnd('\\');
        start.Environment["DROPZONE_NEW"] = unpacked;
        start.Environment["DROPZONE_AUTOSTART"] = run?.GetValue("DropZone") is null ? "0" : "1";
        Process.Start(start)!.Dispose();
    }

    static Version Normalise(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));
}
