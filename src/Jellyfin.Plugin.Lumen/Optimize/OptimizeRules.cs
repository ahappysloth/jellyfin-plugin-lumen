using Jellyfin.Plugin.Lumen.Storage;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>Why a file is left as it is. <see cref="None"/>: it's a candidate.</summary>
public enum OptimizeSkip
{
    None,

    /// <summary>A .strm or other remote file, or a local one Jellyfin has no size for.</summary>
    NoFile,

    /// <summary>Jellyfin hasn't read its video codec, picture size or running time yet.</summary>
    NotProbed,

    /// <summary>HDR10, HDR10+, HLG or Dolby Vision: a re-encode can lose what makes it HDR.</summary>
    Hdr,

    /// <summary>Interlaced: a plain re-encode would bake the combing in.</summary>
    Interlaced,

    /// <summary>Under <see cref="OptimizeRules.MinSize"/>: not worth the work.</summary>
    TooSmall,

    /// <summary>More than 8 bits per sample (or unknown) with H.264 as the target, which few devices play at 10 bits.</summary>
    HighBitDepth,

    /// <summary>Already in the target codec, or a more efficient one.</summary>
    AlreadyEfficient,

    /// <summary>Already so few bits for its picture that a re-encode is unlikely to shrink it.</summary>
    AlreadyCompact,

    /// <summary>Lumen already tried it and it didn't come out smaller, or didn't pass its checks.</summary>
    TriedBefore,

    /// <summary>Lumen already made an optimized copy of it (in another folder; the original stays in the library).</summary>
    AlreadyOptimized,

    /// <summary>An admin put this file's original back, so it isn't optimized again by itself.</summary>
    Undone,

    /// <summary>A DVD-style file (an MPEG program stream) or a disc image: FFmpeg can miss a track that starts late in
    /// one, and nothing would show that the new file lacks it.</summary>
    ProgramStream,
}

/// <summary>What the rules make of one file.</summary>
/// <param name="Skip">Why it's left alone; <see cref="OptimizeSkip.None"/> for a candidate.</param>
/// <param name="EstimatedSize">About how big a candidate would come out, in bytes; 0 otherwise.</param>
public readonly record struct OptimizeDecision(OptimizeSkip Skip, long EstimatedSize)
{
    public bool Eligible => Skip == OptimizeSkip.None;
}

/// <summary>
/// Which video files are worth re-encoding, and about how much each would shrink. Pure: it reads only what Jellyfin's
/// database already knows about a file, so the preview never opens one.
/// <para>
/// The eligibility rules and their thresholds are adapted from Optimisarr's <c>CandidateEvaluator.EvaluateVideo</c> and
/// <c>RuleProfileDefaults</c> (GPL-3.0; see LICENSES/optimisarr.txt): the minimum size, leaving HDR, Dolby Vision and
/// interlaced video alone, H.264 only for 8-bit sources, and the bits-per-pixel floor under which a source is already
/// compact. Lumen adds the codec ranking (a file in a more efficient codec than the target is never a candidate, so
/// choosing H.264 can't grow an HEVC library) and the size estimate, which Optimisarr leaves to a trial encode.
/// </para>
/// </summary>
public static class OptimizeRules
{
    /// <summary>Files under 200 MiB aren't re-encoded.</summary>
    public const long MinSize = 200L * 1024 * 1024;

    /// <summary>
    /// Under this many bits per pixel per second (the file's bitrate over width × height) a source is already compact
    /// for an HEVC target: about a 2 Mbps 1080p file.
    /// </summary>
    public const double HevcFloor = 1.0;

    /// <summary>As <see cref="HevcFloor"/>, for an H.264 target, which needs a richer source to win anything.</summary>
    public const double H264Floor = 2.0;

    /// <summary>What a re-encode at Lumen's quality usually leaves of the video, by source and target codec.</summary>
    private const double H264ToHevc = 0.6;
    private const double OlderToHevc = 0.4;
    private const double OlderToH264 = 0.65;

    // MPEG program streams (a DVD's files and what's ripped from them) and disc images.
    private static readonly string[] ProgramStreamExtensions = [".vob", ".mpg", ".mpeg", ".mpe", ".m2p", ".evo", ".iso", ".img"];

    /// <summary>The quality number software encoders get: visually transparent at 1080p (Optimisarr's presets).</summary>
    public static int Quality(string codec) => codec == OptimizeSettings.H264 ? 20 : 24;

    public static double Floor(string codec) => codec == OptimizeSettings.H264 ? H264Floor : HevcFloor;

    /// <summary>How efficient a codec is, as ffprobe names it: 0 older codecs (MPEG-2, VC-1, MPEG-4), 1 H.264, 2 HEVC
    /// and VP9, 3 AV1.</summary>
    public static int Rank(string? codec) => StorageClassifier.Codec(codec) switch
    {
        StorageClassifier.Av1 => 3,
        StorageClassifier.Hevc => 2,
        StorageClassifier.H264 => 1,
        _ => codec?.Trim().ToLowerInvariant() is "vp9" ? 2 : 0,
    };

    /// <summary>Whether a file's name says it's a DVD-style file or a disc image.</summary>
    public static bool ProgramStream(string path) =>
        ProgramStreamExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why a file must be left alone after all, from what ffprobe has just read of it, when Jellyfin's own record of
    /// it (which the rules went by, and which can be behind the file) didn't say so. Null when nothing does.
    /// </summary>
    public static string? Unfit(MediaFacts source)
    {
        if (source.ProgramStream)
        {
            return "It's a DVD-style file (an MPEG program stream), in which FFmpeg can miss a track that starts late, so it was left as it is.";
        }

        if (source.Hdr)
        {
            return "Its video is HDR, which Jellyfin's record of it doesn't say, so it was left as it is. A library scan brings Jellyfin up to date.";
        }

        return source.Interlaced
            ? "Its video is interlaced, which Jellyfin's record of it doesn't say, so it was left as it is. A library scan brings Jellyfin up to date."
            : null;
    }

    /// <summary>Whether a file is a candidate for a target codec, and about what it would come out at.</summary>
    /// <param name="file">The file, as the storage scan read it.</param>
    /// <param name="codec">The target: <see cref="OptimizeSettings.Hevc"/> or <see cref="OptimizeSettings.H264"/>.</param>
    /// <param name="minSize">The smallest file worth the work, in bytes.</param>
    public static OptimizeDecision Decide(StorageFile file, string codec, long minSize = MinSize)
    {
        if (file.Path is null || file.Size is not { } size || size <= 0)
        {
            return new(OptimizeSkip.NoFile, 0);
        }

        if (string.IsNullOrEmpty(file.VideoCodec) || file.Width <= 0 || file.Height <= 0 || file.Seconds is not { } seconds || seconds <= 0)
        {
            return new(OptimizeSkip.NotProbed, 0);
        }

        if (ProgramStream(file.Path))
        {
            return new(OptimizeSkip.ProgramStream, 0);
        }

        if (file.Hdr is not null)
        {
            return new(OptimizeSkip.Hdr, 0);
        }

        if (file.Interlaced)
        {
            return new(OptimizeSkip.Interlaced, 0);
        }

        if (size < minSize)
        {
            return new(OptimizeSkip.TooSmall, 0);
        }

        if (codec == OptimizeSettings.H264 && file.BitDepth is not (> 0 and <= 8))
        {
            return new(OptimizeSkip.HighBitDepth, 0);
        }

        var rank = Rank(file.VideoCodec);
        if (rank >= Rank(codec))
        {
            return new(OptimizeSkip.AlreadyEfficient, 0);
        }

        // The whole file's bitrate, as Optimisarr measures it: that overstates the video's, so only a file a re-encode
        // clearly can't shrink is skipped here. The size check after a real encode is the backstop.
        var pixels = (double)file.Width * file.Height;
        var floor = Floor(codec);
        if (size * 8.0 / seconds / pixels < floor)
        {
            return new(OptimizeSkip.AlreadyCompact, 0);
        }

        return new(OptimizeSkip.None, Estimate(size, seconds, pixels, file.AudioBitrate, rank, codec, floor));
    }

    /// <summary>
    /// About what the file would weigh re-encoded: its audio and subtitles are copied as they are, and its video
    /// shrinks by the usual share for its codec, but never under the bits a picture of its size needs.
    /// </summary>
    private static long Estimate(long size, double seconds, double pixels, long? audioBitrate, int rank, string codec, double floor)
    {
        // Audio that reports no bitrate is taken as none: the video then looks bigger, and so does the estimate's floor.
        var other = Math.Min((long)((audioBitrate ?? 0) * seconds / 8), size / 2);
        var video = size - other;
        var ratio = codec == OptimizeSettings.H264 ? OlderToH264 : rank == 1 ? H264ToHevc : OlderToHevc;
        var least = floor * pixels * seconds / 8;
        var estimated = other + (long)Math.Max(video * ratio, Math.Min(least, video));
        return Math.Min(estimated, size);
    }
}
