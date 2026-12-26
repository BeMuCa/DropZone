using System.Globalization;

namespace DropZone.Mtp;

/// <summary>
/// Which media someone wants. Months are the finest date there is: a scan knows only the
/// folder a file sits in, not the day it was taken. Both ends are inclusive.
/// </summary>
public sealed record MediaFilter(MediaKind? Kind = null, DateTime? FromMonth = null, DateTime? ToMonth = null)
{
    public bool Matches(MtpItem item) =>
        (Kind is null || MediaClassifier.Classify(item.Name) == Kind) &&
        (FromMonth is null || item.Modified >= FirstOf(FromMonth.Value)) &&
        (ToMonth is null || item.Modified < FirstOf(ToMonth.Value).AddMonths(1));

    /// <summary>Everything after this item in a newest-first scan is older still, or has no date at all.</summary>
    internal bool IsPast(MtpItem item) =>
        FromMonth is { } from && (item.Modified is null || item.Modified < FirstOf(from));

    static DateTime FirstOf(DateTime month) => new(month.Year, month.Month, 1);

    /// <summary>Reads "photos", "videos" or "all" and an optional "2025-08", as agents and shells pass them.</summary>
    public static MediaFilter Parse(string? kind, string? sinceMonth)
    {
        MediaKind? parsedKind = kind?.Trim().ToLowerInvariant() switch
        {
            null or "" or "all" => null,
            "photos" => MediaKind.Photo,
            "videos" => MediaKind.Video,
            _ => throw new ArgumentException($"\"{kind}\" is not a kind. Use photos, videos or all.")
        };

        if (string.IsNullOrWhiteSpace(sinceMonth)) return new MediaFilter(parsedKind);

        return DateTime.TryParseExact(
            sinceMonth.Trim(), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month)
            ? new MediaFilter(parsedKind, month)
            : throw new ArgumentException($"\"{sinceMonth}\" is not a month. Use the form 2025-08.");
    }
}
