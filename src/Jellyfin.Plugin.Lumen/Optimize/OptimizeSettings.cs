using Jellyfin.Plugin.Lumen.Configuration;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>The optimizer's settings as the rest of it reads them, taken from the plugin's configuration.</summary>
/// <param name="Enabled">Whether the optimizer may optimize files. Off, nothing is re-encoded or replaced; what it did
/// while it was on can still be undone, its kept originals deleted, and an interrupted swap put right.</param>
/// <param name="Codec">What video is re-encoded to: <see cref="Hevc"/> or <see cref="H264"/>.</param>
/// <param name="Encoder">How: <see cref="EncoderAuto"/>, <see cref="EncoderHardware"/> or <see cref="EncoderSoftware"/>.</param>
/// <param name="OriginalsDays">How many days a replaced original is kept; 0 keeps it until an admin deletes it. Not
/// applied while <paramref name="Location"/> is <see cref="InFolder"/>.</param>
/// <param name="Location"><see cref="InLibrary"/> (the optimized file takes the original's place) or
/// <see cref="InFolder"/> (it's written under <paramref name="Folder"/> and the library is left alone).</param>
/// <param name="Folder">Where optimized files go for <see cref="InFolder"/>.</param>
/// <param name="Libraries">The libraries files are optimized in, as <see cref="LibrariesOf"/> writes them: one string,
/// so that two settings with the same libraries are equal. Empty, no file is optimized. It narrows only which files
/// a run takes up: Undo, deleting originals and putting an interrupted job right go by what was done, wherever.</param>
/// <param name="Quality">How much of the picture is kept: <see cref="Standard"/>, <see cref="Higher"/> or
/// <see cref="Highest"/>.</param>
/// <param name="HdMbps">The rate 1080p video must be over for a run to pick the file, in Mbps (half of it for 720p and
/// smaller); 0 for any rate. See <see cref="OptimizeRules.WithinLimit"/>.</param>
/// <param name="UhdMbps">The same for 4K.</param>
public sealed record OptimizeSettings(bool Enabled, string Codec, string Encoder, int OriginalsDays, string Location, string? Folder, string Libraries = "", string Quality = OptimizeSettings.Standard, int HdMbps = OptimizeSettings.DefaultHdMbps, int UhdMbps = OptimizeSettings.DefaultUhdMbps)
{
    public const string Hevc = "hevc";
    public const string H264 = "h264";

    public const string EncoderAuto = "auto";
    public const string EncoderHardware = "hardware";
    public const string EncoderSoftware = "software";

    public const string Standard = "standard";
    public const string Higher = "higher";
    public const string Highest = "highest";

    public const string InLibrary = "library";
    public const string InFolder = "folder";

    /// <summary>What an admin is told when the optimizer is on with no library to work in.</summary>
    public const string NoLibraries = "Choose at least one library for the optimizer to work in.";

    /// <summary>What an admin is told when a quality is none of the choices.</summary>
    public const string UnknownQuality = "The quality must be Standard, Higher or Highest.";

    /// <summary>What an admin is told when a data rate is out of range.</summary>
    public const string UnknownMbps = "The data rates must be whole numbers between 0 and 200 Mbps.";

    /// <summary>What an admin is told when the stored place for optimized files is none this version knows.</summary>
    public const string UnknownLocation = "The saved choice of where optimized files go isn't one this version of Lumen knows. Choose it again on the Optimize tab and save.";

    /// <summary>The longest a replaced original can be set to stay before it's deleted.</summary>
    public const int MaxOriginalsDays = 365;

    /// <summary>About what streaming services send at most: under it a file already plays well nearly anywhere, and
    /// a re-encode costs detail for little space.</summary>
    public const int DefaultHdMbps = 8;

    public const int DefaultUhdMbps = 16;

    /// <summary>More than a Blu-ray disc holds, so nothing is ruled out by it.</summary>
    public const int MaxMbps = 200;

    public static bool IsCodec(string? value) => value is Hevc or H264;

    public static bool IsEncoder(string? value) => value is EncoderAuto or EncoderHardware or EncoderSoftware;

    public static bool IsQuality(string? value) => value is Standard or Higher or Highest;

    public static bool IsMbps(int value) => value is >= 0 and <= MaxMbps;

    public static bool IsLocation(string? value) => value is InLibrary or InFolder;

    public static OptimizeSettings From(PluginConfiguration config) => new(
        config.OptimizeEnabled,
        IsCodec(config.OptimizeCodec) ? config.OptimizeCodec : Hevc,
        IsEncoder(config.OptimizeEncoder) ? config.OptimizeEncoder : EncoderAuto,
        Math.Clamp(config.OptimizeOriginalsDays, 0, MaxOriginalsDays),

        // Kept as it is even when it's none of the choices: read as "in the library", it would have files replaced and
        // originals deleted that nobody chose that for. A run stops at it instead.
        config.OptimizeLocation ?? InLibrary,
        string.IsNullOrWhiteSpace(config.OptimizeFolder) ? null : config.OptimizeFolder.Trim(),
        LibrariesOf(config.OptimizeLibraries),
        IsQuality(config.OptimizeQuality) ? config.OptimizeQuality : Standard,
        Math.Clamp(config.OptimizeHdMbps, 0, MaxMbps),
        Math.Clamp(config.OptimizeUhdMbps, 0, MaxMbps));

    /// <summary>The library ids among <paramref name="ids"/>, each once, in one order, as one string. What isn't an
    /// id is left out: it names no library.</summary>
    public static string LibrariesOf(IEnumerable<string?>? ids) => string.Join(
        ',',
        (ids ?? [])
            .Select(id => Guid.TryParse(id?.Trim(), out var library) ? library : Guid.Empty)
            .Where(library => library != Guid.Empty)
            .Select(library => library.ToString("N"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));

    /// <summary>The library ids among <paramref name="ids"/> as they're stored: each once, in one order, written one
    /// way. The admin page goes by the stored ids, so they're written the way it reads them.</summary>
    public static List<string> StoredLibraries(IEnumerable<string?>? ids) =>
        [.. LibrariesOf(ids).Split(',', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>The ids in what <see cref="LibrariesOf"/> wrote.</summary>
    public static IReadOnlySet<Guid> IdsOf(string libraries) =>
        libraries.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToHashSet();

    /// <summary>The chosen libraries' ids.</summary>
    public IReadOnlySet<Guid> LibraryIds() => IdsOf(Libraries);

    /// <summary>
    /// Why <paramref name="folder"/> can't hold optimized files, or null when it can: it must be a full path with no
    /// <c>..</c> in it. Whether it exists and can be written is found out when a file is about to go there.
    /// </summary>
    public static string? FolderProblem(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return "Choose the folder optimized files go in.";
        }

        var path = folder.Trim();
        if (!Path.IsPathFullyQualified(path) || path.Split('/', '\\').Contains("..") || path.Contains('\0', StringComparison.Ordinal))
        {
            return "The folder for optimized files must be a full path, like /media/optimized.";
        }

        return Path.GetPathRoot(path) == path ? "The folder for optimized files can't be a whole drive." : null;
    }
}
