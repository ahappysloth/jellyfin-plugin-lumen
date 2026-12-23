using System.Globalization;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>How a new file's size stands against its original's.</summary>
public enum SizeVerdict
{
    /// <summary>Both sizes are known and the new file is smaller: the only verdict that lets it be used.</summary>
    Smaller,

    /// <summary>The same size, to the byte.</summary>
    Equal,

    /// <summary>The new file is bigger.</summary>
    Larger,

    /// <summary>One of the sizes couldn't be read, or isn't a real size.</summary>
    Unknown,
}

/// <summary>One thing checked about a re-encoded file.</summary>
/// <param name="Name">What was checked.</param>
/// <param name="Passed">Whether the file may go on.</param>
/// <param name="Detail">What was found, in a sentence.</param>
public sealed record VerifyCheck(string Name, bool Passed, string Detail);

/// <summary>
/// Decides whether a re-encoded file is fit to stand in for its original. Pure: it is handed what ffprobe and a full
/// decode found, and every check must pass. Nothing here touches a file; a failed check only ever means the original
/// stays as it is.
/// <para>
/// The checks follow the structural gates of Optimisarr's <c>VerificationEvaluator</c> (GPL-3.0; see
/// LICENSES/optimisarr.txt): the output is readable, has the video asked for, keeps the picture's shape, the running
/// time (within 1 %), every audio and subtitle track, and decodes without errors. Optimisarr can also score the picture
/// against the original (VMAF); Jellyfin's FFmpeg can't, so Lumen doesn't.
/// </para>
/// </summary>
public static class OptimizeVerifier
{
    /// <summary>How far the running time may differ, in percent.</summary>
    public const double DurationTolerancePercent = 1.0;

    /// <summary>A difference in running time this small is never a failure: container rounding on a short clip.</summary>
    public const double DurationSlackSeconds = 0.5;

    /// <summary>How far short of the whole file's running time the video alone may stop, in percent, when the original's
    /// own video length isn't known: audio often runs a little past the picture.</summary>
    public const double VideoTolerancePercent = 2.0;

    /// <summary>The seconds that go with <see cref="VideoTolerancePercent"/>.</summary>
    public const double VideoSlackSeconds = 5;

    /// <summary>How many frames may go missing, in percent of the original's: none should, and this allows only for a
    /// container's count being off by a few.</summary>
    public const double FrameTolerancePercent = 0.1;

    /// <summary>The frames that go with <see cref="FrameTolerancePercent"/>.</summary>
    public const long FrameSlack = 5;

    /// <summary>
    /// Compares two sizes in bytes. Only a new file that is known to be smaller than a known original is
    /// <see cref="SizeVerdict.Smaller"/>; a size that is missing, zero or negative makes it
    /// <see cref="SizeVerdict.Unknown"/>.
    /// </summary>
    public static SizeVerdict CompareSizes(long? original, long? optimized)
    {
        if (original is not > 0 || optimized is not > 0)
        {
            return SizeVerdict.Unknown;
        }

        return optimized < original ? SizeVerdict.Smaller : optimized == original ? SizeVerdict.Equal : SizeVerdict.Larger;
    }

    /// <summary>Every check on a re-encoded file, passed or not, in the order they're shown.</summary>
    /// <param name="source">The original, as probed before the encode.</param>
    /// <param name="output">The new file as probed; null when ffprobe couldn't read it.</param>
    /// <param name="codec">The codec that was asked for.</param>
    /// <param name="decodeErrors">How many errors a full decode of the new file printed; null when the decode didn't run
    /// to the end.</param>
    /// <param name="decodedFrames">How many video frames that decode counted; null when it didn't say.</param>
    public static IReadOnlyList<VerifyCheck> Check(MediaFacts source, MediaFacts? output, string codec, int? decodeErrors, long? decodedFrames = null)
    {
        if (output is null)
        {
            return [new("Readable", false, "ffprobe couldn't read the new file.")];
        }

        return
        [
            new("Readable", true, "ffprobe read the new file."),
            Video(output, codec),
            Picture(source, output),
            Duration(source, output),
            Coverage(source, output, decodedFrames),
            Audio(source, output),
            Subtitles(source, output),
            Decode(decodeErrors),
        ];
    }

    /// <summary>The first failed check's detail, or null when all passed.</summary>
    public static string? Failure(IReadOnlyList<VerifyCheck> checks) => checks.FirstOrDefault(c => !c.Passed)?.Detail;

    private static VerifyCheck Video(MediaFacts output, string codec) =>
        string.Equals(output.VideoCodec, codec, StringComparison.OrdinalIgnoreCase)
            ? new("Video", true, $"The video is {codec}.")
            : new("Video", false, $"The new file's video is {output.VideoCodec ?? "missing"}, not {codec}.");

    private static VerifyCheck Picture(MediaFacts source, MediaFacts output)
    {
        if (source.Width <= 0 || source.Height <= 0 || output.Width != source.Width || output.Height != source.Height)
        {
            return new("Picture", false, Invariant($"The picture was {source.Width}×{source.Height} and is now {output.Width}×{output.Height}."));
        }

        // Fewer bits per sample would band gradients the original shows smoothly; more is harmless but isn't asked for.
        return source.BitDepth is { } depth && output.BitDepth != depth
            ? new("Picture", false, Invariant($"The picture was {depth}-bit and is now {output.BitDepth?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}-bit."))
            : new("Picture", true, Invariant($"The picture is still {source.Width}×{source.Height}."));
    }

    private static VerifyCheck Duration(MediaFacts source, MediaFacts output)
    {
        if (source.Seconds is not { } original || output.Seconds is not { } optimized)
        {
            return new("Duration", false, "The running time couldn't be read, so it can't be compared.");
        }

        var drift = Math.Abs(original - optimized);
        return drift <= Math.Max(DurationSlackSeconds, original * DurationTolerancePercent / 100)
            ? new("Duration", true, Invariant($"The running time is within {drift:0.##} s of the original's."))
            : new("Duration", false, Invariant($"The original runs {original:0.#} s and the new file {optimized:0.#} s."));
    }

    /// <summary>
    /// The picture runs as long as it did. The running time above is the whole file's, which copied audio keeps up even
    /// when part of the video didn't come through; so the video's own length and frame count are compared wherever the
    /// two files say what they are.
    /// </summary>
    private static VerifyCheck Coverage(MediaFacts source, MediaFacts output, long? decodedFrames)
    {
        if (output.VideoSeconds is { } now)
        {
            var (was, allowed) = source.VideoSeconds is { } own
                ? (own, Math.Max(DurationSlackSeconds, own * DurationTolerancePercent / 100))
                : (source.Seconds ?? 0, Math.Max(VideoSlackSeconds, (source.Seconds ?? 0) * VideoTolerancePercent / 100));
            if (was - now > allowed)
            {
                return new("Video length", false, Invariant($"The original's video runs {was:0.#} s and the new file's only {now:0.#} s."));
            }
        }

        if (source.VideoFrames is { } frames && decodedFrames is { } decoded && frames - decoded > Math.Max(FrameSlack, frames * FrameTolerancePercent / 100))
        {
            return new("Video length", false, Invariant($"The original has {frames} frames of video and the new file only {decoded}."));
        }

        return new("Video length", true, "The video runs as long as the original's.");
    }

    private static VerifyCheck Audio(MediaFacts source, MediaFacts output) =>
        source.AudioCodecs.SequenceEqual(output.AudioCodecs, StringComparer.OrdinalIgnoreCase)
            ? new("Audio", true, Invariant($"All {source.AudioCodecs.Count} audio tracks were copied."))
            : new("Audio", false, Invariant($"The original has {source.AudioCodecs.Count} audio tracks ({string.Join(", ", source.AudioCodecs)}) and the new file {output.AudioCodecs.Count} ({string.Join(", ", output.AudioCodecs)})."));

    private static VerifyCheck Subtitles(MediaFacts source, MediaFacts output) =>
        source.Subtitles == output.Subtitles
            ? new("Subtitles", true, Invariant($"All {source.Subtitles} subtitle tracks were kept."))
            : new("Subtitles", false, Invariant($"The original has {source.Subtitles} subtitle tracks and the new file {output.Subtitles}."));

    private static VerifyCheck Decode(int? errors) => errors switch
    {
        0 => new("Decode", true, "The new file decodes from start to end without errors."),
        null => new("Decode", false, "The new file couldn't be decoded to the end."),
        _ => new("Decode", false, Invariant($"Decoding the new file gave {errors} errors.")),
    };

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
