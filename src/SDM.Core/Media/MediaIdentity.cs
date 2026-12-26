using System.Text.RegularExpressions;
using SDM.Core.Classification;

namespace SDM.Core.Media;

/// <summary>How a download should be organized, decided by the user ("this is Dark (2017)", "just put it in Video", "this folder").</summary>
public sealed record MediaIdentity
{
    public MediaKind Kind { get; init; } = MediaKind.Series;
    public string? Title { get; init; }
    public int? Year { get; init; }
    public int? TmdbId { get; init; }

    /// <summary>Server library to use (by name); null = choose as usual.</summary>
    public string? LibraryName { get; init; }

    /// <summary>Exact folder chosen by the user (overrides everything).</summary>
    public string? Folder { get; init; }

    /// <summary>"Not a series / don't organize": plain video folder, original name.</summary>
    public bool NoOrganize { get; init; }

    public static MediaIdentity Plain => new() { Kind = MediaKind.Unknown, NoOrganize = true };

    public string Describe() =>
        NoOrganize ? "—" : Folder is { } f ? f : Year is int y ? $"{Title} ({y})" : Title ?? "?";
}

/// <summary>
/// "Links from this server folder are this series": learned when the user identifies a group and ticks "remember".
/// Matching is on the host and the start of the path (e.g. dl.site.com + /Series/Dark/).
/// </summary>
public sealed partial class PathRule
{
    public string Host { get; set; } = "";
    public string PathPrefix { get; set; } = "/";
    public MediaKind Kind { get; set; } = MediaKind.Series;
    public string? Title { get; set; }
    public int? Year { get; set; }
    public int? TmdbId { get; set; }
    public string? LibraryName { get; set; }
    public string? Folder { get; set; }
    public bool NoOrganize { get; set; }
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;

    public bool Matches(Uri url) =>
        url.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)
        && Uri.UnescapeDataString(url.AbsolutePath).StartsWith(PathPrefix, StringComparison.OrdinalIgnoreCase);

    public MediaIdentity ToIdentity() => new()
    {
        Kind = Kind, Title = Title, Year = Year, TmdbId = TmdbId, LibraryName = LibraryName, Folder = Folder, NoOrganize = NoOrganize
    };

    public static PathRule From(Uri sample, MediaIdentity id) => new()
    {
        Host = sample.Host,
        PathPrefix = ServerFolder(sample),
        Kind = id.Kind, Title = id.Title, Year = id.Year, TmdbId = id.TmdbId, LibraryName = id.LibraryName,
        Folder = id.Folder, NoOrganize = id.NoOrganize,
    };

    /// <summary>
    /// The folder on the server that holds a show: the file's folder, minus trailing season / quality folders
    /// (".../Dark/S01/720p/x.mkv" → "/.../Dark/").
    /// </summary>
    public static string ServerFolder(Uri url)
    {
        var parts = Uri.UnescapeDataString(url.AbsolutePath).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); // file
        while (parts.Count > 1 && SeasonOrQuality().IsMatch(parts[^1])) parts.RemoveAt(parts.Count - 1);
        return "/" + string.Join('/', parts) + (parts.Count > 0 ? "/" : "");
    }

    [GeneratedRegex(@"^(?:S\d{1,2}|Season[\s._\-]*\d{1,2}|فصل[\s._\-]*\d{1,2}|\d{3,4}p|x26[45]|hevc|web-?dl|bluray|dubbed|softsub|hardsub)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonOrQuality();
}
