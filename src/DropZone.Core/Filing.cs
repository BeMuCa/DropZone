using System.IO;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace DropZone.Core;

/// <summary>
/// Where received files go instead of the dated folder. Every field that is filled in has to
/// match. The folder is below the Received folder.
/// </summary>
public sealed class FilingRule
{
    /// <summary>With * and ? it describes the whole name; without them the name has to contain it.</summary>
    public string Name { get; set; } = "";

    public string Extension { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Folder { get; set; } = "";

    public FilingRule Copy() => (FilingRule)MemberwiseClone();

    bool Matches(string fileName, string sender)
    {
        var name = Plain(fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..]);
        var (wantedName, wantedExtension, wantedSender) = (Plain(Name), Plain(Extension).TrimStart('*').TrimStart('.'), Plain(Sender));

        // A row that is still being filled in must not swallow everything.
        if (Folder.Trim().Length == 0 || wantedName.Length + wantedExtension.Length + wantedSender.Length == 0) return false;

        return (wantedName.Length == 0 || NameMatches(name, wantedName)) &&
               (wantedExtension.Length == 0 || name.EndsWith("." + wantedExtension, StringComparison.OrdinalIgnoreCase)) &&
               (wantedSender.Length == 0 || Plain(sender).Equals(wantedSender, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Apple devices may send ä as a and two dots; Windows keyboards type one character.</summary>
    static string Plain(string text)
    {
        try { return text.Trim().Normalize(); }
        catch (ArgumentException) { return text.Trim(); } // not valid Unicode, which a sender can put in a name
    }

    static bool NameMatches(string name, string pattern) =>
        pattern.AsSpan().IndexOfAny('*', '?') >= 0
            ? FileSystemName.MatchesSimpleExpression(pattern, name)
            : name.Contains(pattern, StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder of the first rule that matches, or null for the dated folder.</summary>
    public static string? FolderFor(IEnumerable<FilingRule> rules, string fileName, string sender) =>
        rules.FirstOrDefault(r => r.Matches(fileName, sender))?.Folder.Trim();
}

/// <summary>
/// Turns a folder name that came from a message or a rule into a path below a root. A name that is
/// not plainly a folder is refused rather than repaired: a repaired one files things where nobody
/// looks for them.
/// </summary>
public static class SafeFolder
{
    const int MaxLength = 100;

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool TryResolve(string root, string? name, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxLength) return false;

        // iOS may send "ü" as two characters, which Windows would take for a different folder.
        try { name = name.Normalize(); }
        catch (ArgumentException) { return false; } // not valid Unicode

        var segments = name.Split('/', '\\');
        if (!segments.All(IsPlain)) return false;

        path = Path.GetFullPath(Path.Combine([root, .. segments]));
        return path.StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && !PassesLink(root, path);
    }

    /// <summary>
    /// True when <paramref name="path"/> or a folder between it and <paramref name="root"/> is a junction
    /// or symlink, which leads somewhere the name does not say. The root itself may be one.
    /// </summary>
    public static bool PassesLink(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var at = Path.GetFullPath(path); at.Length > root.Length; at = Path.GetDirectoryName(at)!)
        {
            // The attribute first: drives that know no links, such as exFAT, may fail when asked for the target.
            // The target as well: files kept in a cloud carry the attribute too.
            var folder = new DirectoryInfo(at);
            if (folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint) && folder.LinkTarget is not null)
                return true;
        }

        return false;
    }

    /// <summary>Windows drops trailing dots and spaces, and gives device names a meaning of their own.</summary>
    static bool IsPlain(string segment) =>
        segment.Length > 0 && segment == segment.Trim() && !segment.EndsWith('.') &&
        segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !Reserved.Contains(segment.Split('.')[0].TrimEnd());
}

/// <summary>The folder a transfer arrives in: when, and from whom.</summary>
public static class DatedFolder
{
    public static bool Is(string name) => Regex.IsMatch(name, @"^\d{4}-\d\d-\d\d \d\d-\d\d-\d\d ");
}

/// <summary>Reads "folder Invoices" out of a message. Only a message that is nothing else counts.</summary>
public static class FolderCommand
{
    public static bool TryParse(string message, out string folder)
    {
        folder = "";
        var text = message.Trim();
        if (text.Contains('\n') || !text.StartsWith("folder ", StringComparison.OrdinalIgnoreCase)) return false;

        folder = text["folder ".Length..].Trim();
        return folder.Length > 0;
    }
}
