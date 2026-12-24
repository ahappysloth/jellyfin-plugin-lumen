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
public sealed record OptimizeSettings(bool Enabled, string Codec, string Encoder, int OriginalsDays, string Location, string? Folder)
{
    public const string Hevc = "hevc";
    public const string H264 = "h264";

    public const string EncoderAuto = "auto";
    public const string EncoderHardware = "hardware";
    public const string EncoderSoftware = "software";

    public const string InLibrary = "library";
    public const string InFolder = "folder";

    /// <summary>The longest a replaced original can be set to stay before it's deleted.</summary>
    public const int MaxOriginalsDays = 365;

    public static bool IsCodec(string? value) => value is Hevc or H264;

    public static bool IsEncoder(string? value) => value is EncoderAuto or EncoderHardware or EncoderSoftware;

    public static bool IsLocation(string? value) => value is InLibrary or InFolder;

    public static OptimizeSettings From(PluginConfiguration config) => new(
        config.OptimizeEnabled,
        IsCodec(config.OptimizeCodec) ? config.OptimizeCodec : Hevc,
        IsEncoder(config.OptimizeEncoder) ? config.OptimizeEncoder : EncoderAuto,
        Math.Clamp(config.OptimizeOriginalsDays, 0, MaxOriginalsDays),
        IsLocation(config.OptimizeLocation) ? config.OptimizeLocation : InLibrary,
        string.IsNullOrWhiteSpace(config.OptimizeFolder) ? null : config.OptimizeFolder.Trim());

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
