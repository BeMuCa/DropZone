using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace DropZone.Core;

public sealed record PairedDevice(string Fingerprint, string Alias);

/// <summary>The protocol belongs to it: without encryption anyone could claim the fingerprint.</summary>
public sealed record LastRecipient(string Fingerprint, string Alias, string Protocol);

public sealed class Settings
{
    /// <summary>Everything the tool produces lives under this one folder.</summary>
    public string RootFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DropZone");

    public string Alias { get; set; } = Environment.MachineName;

    public bool ReceiveOnStart { get; set; } = true;

    /// <summary>Take incoming files without asking. Off means every transfer waits for a click.</summary>
    public bool AutoAccept { get; set; } = true;

    /// <summary>PIN a sender has to supply. Empty asks for none.</summary>
    public string Pin { get; set; } = "";

    /// <summary>Devices allowed to start scripts here, recognised by certificate fingerprint.</summary>
    public List<PairedDevice> PairedDevices { get; set; } = [];

    public bool IsPaired(string fingerprint) =>
        PairedDevices.Any(d => d.Fingerprint.Equals(fingerprint, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Where received files go, first match wins. Changing it means assigning a new list: transfers
    /// read this one on their own thread.
    /// </summary>
    public IReadOnlyList<FilingRule> FilingRules { get; set; } = [];

    /// <summary>What to import by itself when an iPhone is attached and unlocked.</summary>
    public bool AutoImportPhotos { get; set; }

    public bool AutoImportVideos { get; set; }

    /// <summary>Master switch for running scripts asked for by another device.</summary>
    public bool AllowRemoteScripts { get; set; }

    /// <summary>Answer requests from the iPhone's Shortcuts app, over plain HTTP.</summary>
    public bool ShortcutsEnabled { get; set; }

    public int ShortcutPort { get; set; } = 53318;

    /// <summary>What every such request has to bring along. Empty lets nobody in.</summary>
    public string ShortcutToken { get; set; } = "";

    public void RenewShortcutToken() => ShortcutToken = RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>Sends the clipboard to <see cref="SendClipboardTo"/>, for example "Ctrl+Alt+V". Empty is off.</summary>
    public string ClipboardHotkey { get; set; } = "";

    /// <summary>The device last sent to from the panel.</summary>
    public LastRecipient? SendClipboardTo { get; set; }

    /// <summary>Put text from paired devices into the clipboard as it arrives.</summary>
    public bool ReceivedTextToClipboard { get; set; }

    /// <summary>
    /// Extension to command-line prefix. DropZone appends the quoted script path and any
    /// arguments, so ".py": "py -3" runs  py -3 "C:\...\Timer.py" 5.
    /// </summary>
    public Dictionary<string, string> Interpreters { get; set; } = DefaultInterpreters.Create();

    public string ReceivedFolder => Path.Combine(RootFolder, "Received");
    public string SentFolder => Path.Combine(RootFolder, "Sent");
    public string PhotoFolder => Path.Combine(RootFolder, "iPhone");
    public string ScriptsFolder => Path.Combine(RootFolder, "Scripts");

    public string HistoryPath => Path.Combine(RootFolder, "history.json");
    public string ScriptConfigPath => Path.Combine(ScriptsFolder, "scripts.json");
    public string LedgerPath => Path.Combine(RootFolder, "imported.txt");

    public void EnsureFolders()
    {
        foreach (var folder in new[] { RootFolder, ReceivedFolder, SentFolder, PhotoFolder, ScriptsFolder })
            Directory.CreateDirectory(folder);
    }

    /// <summary>
    /// Where settings.json lives. Tests must point this at a temp folder: constructing a service
    /// writes the settings back, so a test run with throwaway settings would otherwise overwrite
    /// the real ones and move the whole installation to a temp directory.
    /// </summary>
    public static string? ConfigDirectoryOverride { get; set; }

    static string ConfigDirectory =>
        ConfigDirectoryOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DropZone");

    /// <summary>This PC's certificate. The app and the MCP server share it, so peers see one device.</summary>
    public static string IdentityPath => Path.Combine(ConfigDirectory, "identity.pfx");

    static string ConfigPath => Path.Combine(ConfigDirectory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath)) ?? new Settings();

                // Settings written before a new extension was supported would otherwise never
                // learn about it, so fill gaps rather than replacing what the user edited.
                foreach (var (extension, command) in DefaultInterpreters.Create())
                    loaded.Interpreters.TryAdd(extension, command);

                return loaded;
            }
        }
        catch (Exception)
        {
            // A corrupt settings file should not stop the app starting.
        }

        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
