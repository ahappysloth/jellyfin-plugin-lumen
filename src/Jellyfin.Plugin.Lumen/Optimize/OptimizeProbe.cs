using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What ffprobe says is in a file.</summary>
/// <param name="Seconds">How long it runs; null when ffprobe doesn't say.</param>
/// <param name="VideoCodec">The main video stream's codec; null when there is none.</param>
/// <param name="Width">Its width in pixels.</param>
/// <param name="Height">Its height in pixels.</param>
/// <param name="BitDepth">Its bits per sample; null when unknown.</param>
/// <param name="AudioCodecs">Each audio track's codec, in order.</param>
/// <param name="Subtitles">How many subtitle tracks.</param>
/// <param name="Marked">Whether it carries Lumen's (or Optimisarr's) optimized tag.</param>
public sealed record MediaFacts(
    double? Seconds,
    string? VideoCodec,
    int Width,
    int Height,
    int? BitDepth,
    IReadOnlyList<string> AudioCodecs,
    int Subtitles,
    bool Marked)
{
    /// <summary>Gets how many video streams come before the main one: cover art placed first is a video stream too,
    /// and FFmpeg counts it when a stream is named by its position.</summary>
    public int VideoOrdinal { get; init; }

    /// <summary>Gets the time the file starts at: broadcast recordings seldom start at 0.</summary>
    public double StartSeconds { get; init; }

    /// <summary>Gets the time of the file that's 0 in a re-encode of it (<see cref="OptimizeCommand.Build"/>). In a
    /// transport stream FFmpeg counts from the first of the streams it's given, and the data streams aren't: one that
    /// starts before the rest doesn't count.</summary>
    public double EncodedFromSeconds { get; init; }

    /// <summary>Gets how long the main video stream itself runs, where the container says; null when it doesn't.</summary>
    public double? VideoSeconds { get; init; }

    /// <summary>Gets the main video stream's frame count, where the container keeps one; null when it doesn't.</summary>
    public long? VideoFrames { get; init; }

    /// <summary>Gets the main video stream's average frames a second; null when ffprobe doesn't say. Good enough to
    /// show how far an encode has got, not to check a file by.</summary>
    public double? FrameRate { get; init; }

    /// <summary>Gets each subtitle track's codec, in order.</summary>
    public IReadOnlyList<string> SubtitleCodecs { get; init; } = [];

    /// <summary>Gets a value indicating whether the main video is interlaced, by its field order.</summary>
    public bool Interlaced { get; init; }

    /// <summary>Gets a value indicating whether the main video is HDR or Dolby Vision, by its transfer curve or the
    /// metadata it carries.</summary>
    public bool Hdr { get; init; }

    /// <summary>Gets a value indicating whether the container is an MPEG program stream, whatever the file is called.</summary>
    public bool ProgramStream { get; init; }
}

/// <summary>Reads ffprobe's JSON (<see cref="OptimizeCommand.Probe"/>) into <see cref="MediaFacts"/>. Pure.</summary>
public static partial class OptimizeProbe
{
    /// <summary>The facts, or null when the text isn't ffprobe's JSON for a media file.</summary>
    public static MediaFacts? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? videoCodec = null;
            int width = 0, height = 0;
            int? bitDepth = null;
            var audio = new List<string>();
            var subtitles = new List<string>();
            int videoStreams = 0, videoOrdinal = 0;
            double? videoSeconds = null;
            long? videoFrames = null;
            double? frameRate = null;
            bool interlaced = false, hdr = false;
            double? firstKept = null;
            foreach (var stream in streams.EnumerateArray())
            {
                var codec = Text(stream, "codec_name") ?? string.Empty;
                switch (Text(stream, "codec_type"))
                {
                    // Cover art and posters are video streams too, marked as attached pictures: not the film.
                    case "video" when videoCodec is null && !AttachedPicture(stream):
                        videoCodec = codec;
                        videoOrdinal = videoStreams++;
                        width = Number(stream, "width") ?? 0;
                        height = Number(stream, "height") ?? 0;
                        bitDepth = Depth(Text(stream, "pix_fmt"), Number(stream, "bits_per_raw_sample"));
                        videoSeconds = Seconds(Text(stream, "duration")) ?? Clock(Tag(stream, "DURATION"));
                        videoFrames = long.TryParse(Text(stream, "nb_frames"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames) && frames > 0 ? frames : null;
                        frameRate = Rate(Text(stream, "avg_frame_rate"));
                        interlaced = Text(stream, "field_order") is "tt" or "bb" or "tb" or "bt";
                        hdr = Text(stream, "color_transfer") is "smpte2084" or "arib-std-b67" || HdrSideData(stream);
                        break;
                    case "video":
                        videoStreams++;
                        break;
                    case "audio":
                        audio.Add(codec);
                        break;
                    case "subtitle":
                        subtitles.Add(codec);
                        break;
                    default:
                        continue;
                }

                if (Time(Text(stream, "start_time")) is { } begins && !(begins >= firstKept))
                {
                    firstKept = begins;
                }
            }

            double? seconds = null;
            var start = 0d;
            var marked = false;
            var programStream = false;
            var transportStream = false;
            if (root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
            {
                seconds = Seconds(Text(format, "duration"));
                start = Time(Text(format, "start_time")) ?? 0;

                // "mpeg" is the program stream; a transport stream is "mpegts", which names its tracks up front.
                var formats = (Text(format, "format_name") ?? string.Empty).Split(',');
                programStream = formats.Contains("mpeg", StringComparer.OrdinalIgnoreCase);
                transportStream = formats.Contains("mpegts", StringComparer.OrdinalIgnoreCase);
                if (format.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                {
                    // ffprobe reports tag keys in whatever case the container kept them.
                    marked = tags.EnumerateObject().Any(t =>
                        t.Name.Equals(OptimizeCommand.MarkerKey, StringComparison.OrdinalIgnoreCase)
                        || t.Name.Equals(OptimizeCommand.OptimisarrMarkerKey, StringComparison.OrdinalIgnoreCase));
                }
            }

            return new MediaFacts(seconds, videoCodec, width, height, bitDepth, audio, subtitles.Count, marked)
            {
                VideoOrdinal = videoOrdinal,
                StartSeconds = start,
                EncodedFromSeconds = transportStream ? firstKept ?? start : start,
                VideoSeconds = videoSeconds,
                VideoFrames = videoFrames,
                FrameRate = frameRate,
                SubtitleCodecs = subtitles,
                Interlaced = interlaced,
                Hdr = hdr,
                ProgramStream = programStream,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The packet count from ffprobe's JSON for <see cref="OptimizeCommand.CountFrames"/>; null when it has
    /// none.</summary>
    public static long? Packets(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array
                && streams.GetArrayLength() == 1
                && long.TryParse(Text(streams[0], "nb_read_packets"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var packets) && packets > 0
                ? packets
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Bits per sample from ffprobe's own count when it gives one, else from the pixel format's name
    /// (<c>yuv420p10le</c> is 10, <c>yuv420p</c> 8); null without either. After Optimisarr's <c>PixelFormatInfo</c>
    /// (GPL-3.0; see LICENSES/optimisarr.txt).
    /// </summary>
    internal static int? Depth(string? pixelFormat, int? bitsPerRawSample)
    {
        if (bitsPerRawSample > 0)
        {
            return bitsPerRawSample;
        }

        if (string.IsNullOrWhiteSpace(pixelFormat))
        {
            return null;
        }

        var match = DepthSuffix().Match(pixelFormat.ToLowerInvariant());
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 8;
    }

    private static double? Seconds(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0 ? d : null;

    private static double? Time(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;

    /// <summary>ffprobe gives a rate as a fraction: <c>24000/1001</c>, or <c>0/0</c> when it has none.</summary>
    private static double? Rate(string? text)
    {
        var parts = text?.Split('/');
        return parts is { Length: 2 } && Seconds(parts[0]) is { } frames && Seconds(parts[1]) is { } per ? frames / per : null;
    }

    /// <summary>Matroska keeps a stream's length as a tag, written as a clock time: <c>01:58:03.120000000</c>.</summary>
    private static double? Clock(string? text)
    {
        var parts = text?.Split(':');
        return parts is { Length: 3 }
            && double.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            && double.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && hours >= 0 && minutes >= 0 && seconds >= 0 && (hours * 3600) + (minutes * 60) + seconds is > 0 and var total
            ? total
            : null;
    }

    private static string? Tag(JsonElement stream, string name)
    {
        if (!stream.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var tag in tags.EnumerateObject())
        {
            if (tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && tag.Value.ValueKind == JsonValueKind.String)
            {
                return tag.Value.GetString();
            }
        }

        return null;
    }

    private static bool AttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition)
        && disposition.ValueKind == JsonValueKind.Object
        && Number(disposition, "attached_pic") == 1;

    /// <summary>Whether a video stream carries HDR10, HDR10+ or Dolby Vision metadata (ffprobe's
    /// <c>side_data_list</c>): Dolby Vision profile 5 says nothing of itself in its transfer curve.</summary>
    private static bool HdrSideData(JsonElement stream) =>
        stream.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array
        && list.EnumerateArray().Any(d => d.ValueKind == JsonValueKind.Object && Text(d, "side_data_type") is { } type
            && (type.Contains("DOVI", StringComparison.OrdinalIgnoreCase) || type.Contains("Mastering display", StringComparison.OrdinalIgnoreCase)
                || type.Contains("Content light", StringComparison.OrdinalIgnoreCase) || type.Contains("HDR Dynamic", StringComparison.OrdinalIgnoreCase)));

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A number ffprobe gives as a number or as a string of digits.</summary>
    private static int? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
    }

    [GeneratedRegex("(10|12|14|16)(?:le|be)?$")]
    private static partial Regex DepthSuffix();
}
