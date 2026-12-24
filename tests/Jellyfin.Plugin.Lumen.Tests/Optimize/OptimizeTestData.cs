using Jellyfin.Plugin.Lumen.Storage;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

internal static class OptimizeTestData
{
    public const long Gb = 1_000_000_000;

    public static readonly Guid Movies = Guid.NewGuid();
    public static readonly Guid Shows = Guid.NewGuid();

    /// <summary>What a test's configuration gives the optimizer to work in: the library <see cref="File"/> puts a
    /// film in unless told otherwise.</summary>
    public static List<string> Chosen => [Movies.ToString("N")];

    /// <summary>A two-hour 1080p H.264 film unless told otherwise.</summary>
    public static StorageFile File(
        string name = "Heat (1995)",
        long? size = 12 * Gb,
        string? codec = "h264",
        int width = 1920,
        int height = 1080,
        int? bitDepth = 8,
        bool interlaced = false,
        string? hdr = null,
        double? seconds = 7200,
        long? audioBitrate = 640_000,
        string? path = "",
        Guid? library = null) => new(
            Guid.NewGuid(),
            name,
            path == string.Empty ? $"/media/movies/{name}/{name}.mkv" : path,
            [library ?? Movies],
            size,
            "mkv",
            codec,
            width,
            height,
            bitDepth,
            interlaced,
            hdr,
            size is { } s && seconds is { } d ? (long)(s * 8 / d) : null,
            audioBitrate,
            seconds);
}
