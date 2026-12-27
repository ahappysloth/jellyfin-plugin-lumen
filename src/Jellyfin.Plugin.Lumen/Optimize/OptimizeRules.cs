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

    /// <summary>Worth optimizing, but in none of the libraries the optimizer was given to work in.</summary>
    OtherLibrary,

    /// <summary>It would shrink, but its video runs at no more than the data rate the admin set.</summary>
    WithinLimit,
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

    /// <summary>How many tries in a row at one file may end in a failure that has it tried again (a run cut short, a
    /// check that couldn't be run) before Lumen waits <see cref="RetryWaitDays"/> days to try it once more.</summary>
    public const int MaxTries = 3;

    /// <summary>What's added to the reason of a try that put its file on that wait.</summary>
    public const string PacedNote = " That makes three tries in a row that didn't get through, so Lumen waits a week before trying this file again. Press Try again to have it tried at the next run.";

    /// <summary>How many days a file whose tries keep not getting through is left before the next one.</summary>
    public const int RetryWaitDays = 7;

    /// <summary>
    /// Under this many bits per pixel per second (the file's bitrate over width × height) a source is already compact
    /// for an HEVC target: about a 2 Mbps 1080p file.
    /// </summary>
    public const double HevcFloor = 1.0;

    /// <summary>As <see cref="HevcFloor"/>, for an H.264 target, which needs a richer source to win anything.</summary>
    public const double H264Floor = 2.0;

    /// <summary>What a re-encode at Standard quality usually leaves of the video, by source and target codec.</summary>
    private const double H264ToHevc = 0.6;
    private const double OlderToHevc = 0.4;
    private const double OlderToH264 = 0.65;

    // MPEG program streams (a DVD's files and what's ripped from them) and disc images.
    private static readonly string[] ProgramStreamExtensions = [".vob", ".mpg", ".mpeg", ".mpe", ".m2p", ".evo", ".iso", ".img"];

    /// <summary>The quality number software encoders get, lower for a better picture: Optimisarr's presets for
    /// Standard, and from there down by <see cref="Finer"/>.</summary>
    public static int Quality(string codec, string quality) => (codec == OptimizeSettings.H264 ? 20 : 24) - Finer(quality);

    /// <summary>How many steps below Standard's a quality's number is. One this version doesn't know, or none (a
    /// result from before there was a choice), is Standard.</summary>
    public static int Finer(string? quality) => quality switch
    {
        OptimizeSettings.Highest => 4,
        OptimizeSettings.Higher => 2,
        _ => 0,
    };

    public static double Floor(string codec) => codec == OptimizeSettings.H264 ? H264Floor : HevcFloor;

    /// <summary>
    /// Whether a file's video runs at no more than the rate the settings leave alone: the video's own, so a film isn't
    /// picked for its big soundtracks, which are copied as they are. A file that lacks what this reads isn't.
    /// </summary>
    public static bool WithinLimit(StorageFile file, OptimizeSettings settings)
    {
        if (file.Size is not { } size || file.Seconds is not { } seconds || seconds <= 0)
        {
            return false;
        }

        var limit = StorageClassifier.Resolution(file.Width, file.Height) switch
        {
            StorageClassifier.Uhd4K => settings.UhdMbps,
            StorageClassifier.Hd1080 => settings.HdMbps,
            _ => settings.HdMbps / 2.0,
        };
        return limit > 0 && (size - Audio(size, seconds, file.AudioBitrate)) * 8 / seconds <= limit * 1_000_000;
    }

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

    /// <summary>
    /// A record as it's to be written: one that says "try this file again" says "but not for a week" when it's the
    /// last of <see cref="MaxTries"/> or more in a row that ended that way for the same file. A file no night is long
    /// enough for, or whose checks can never be run, would otherwise be started again every night for good, each try
    /// adding a result. It's only ever a wait, never the end of trying: a file that was just unlucky three nights
    /// running (cut off by the end of the run each time) gets its turn again, and so does every file once a fault of
    /// the server's (an ffprobe that won't start) is put right. An admin's "Try again" ends the wait.
    /// </summary>
    /// <param name="record">The record about to be written.</param>
    /// <param name="history">Every record so far, oldest first.</param>
    public static OptimizeRecord Paced(OptimizeRecord record, IReadOnlyList<OptimizeRecord> history)
    {
        if (record is not { State: OptimizeState.Failed, Retry: true })
        {
            return record;
        }

        var tries = 1;
        for (var i = history.Count - 1; i >= 0 && tries < MaxTries; i--)
        {
            var earlier = history[i];
            if (earlier.Id == record.Id || !OptimizePaths.Same(earlier.Source, record.Source))
            {
                continue;
            }

            // Only tries at this same file, for this same format, one after the other.
            if (earlier is not { State: OptimizeState.Failed, Retry: true } || earlier.SourceSize != record.SourceSize || earlier.ToCodec != record.ToCodec)
            {
                break;
            }

            tries++;
        }

        return tries < MaxTries
            ? record
            : record with { RetryAfter = record.At.AddDays(RetryWaitDays), Reason = (Unpaced(record.Reason) + PacedNote).TrimStart() };
    }

    /// <summary>A result's reason without <see cref="PacedNote"/>, for one that isn't waiting its week or any more.</summary>
    public static string? Unpaced(string? reason) => reason?.Replace(PacedNote, string.Empty, StringComparison.Ordinal);

    /// <summary>Whether a file is a candidate for a target codec, and about what it would come out at.</summary>
    /// <param name="file">The file, as the storage scan read it.</param>
    /// <param name="codec">The target: <see cref="OptimizeSettings.Hevc"/> or <see cref="OptimizeSettings.H264"/>.</param>
    /// <param name="quality">The quality it would be re-encoded at: it changes the estimate, never whether the file is
    /// one.</param>
    /// <param name="minSize">The smallest file worth the work, in bytes.</param>
    public static OptimizeDecision Decide(StorageFile file, string codec, string quality, long minSize = MinSize)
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

        return new(OptimizeSkip.None, Estimate(size, seconds, pixels, file.AudioBitrate, rank, codec, quality, floor));
    }

    /// <summary>How much bigger than at Standard the video comes out, over a library. Measured on real films, where a
    /// file that would come out no smaller counts as the original it's kept as.</summary>
    private static double Bigger(string quality) => quality switch
    {
        OptimizeSettings.Highest => 1.5,
        OptimizeSettings.Higher => 1.25,
        _ => 1,
    };

    /// <summary>
    /// About what the file would weigh re-encoded: its audio and subtitles are copied as they are, and its video
    /// shrinks by the usual share for its codec, but never under the bits a picture of its size needs.
    /// </summary>
    private static long Estimate(long size, double seconds, double pixels, long? audioBitrate, int rank, string codec, string quality, double floor)
    {
        var other = Audio(size, seconds, audioBitrate);
        var video = size - other;

        // Both the share and the least go up with the quality, or a small film would promise the same saving at each one.
        var ratio = (codec == OptimizeSettings.H264 ? OlderToH264 : rank == 1 ? H264ToHevc : OlderToHevc) * Bigger(quality);
        var least = floor * Bigger(quality) * pixels * seconds / 8;
        var estimated = other + (long)Math.Max(video * ratio, Math.Min(least, video));
        return Math.Min(estimated, size);
    }

    /// <summary>About how much of a file is audio. One that reports no bitrate is taken to have none: the video then
    /// looks bigger. A bitrate that can't be right, being more than the file holds, is taken as half of it.</summary>
    private static long Audio(long size, double seconds, long? bitrate)
    {
        var audio = (long)((bitrate ?? 0) * seconds / 8);
        return audio < size ? audio : size / 2;
    }
}
