using System.Globalization;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>One re-encode: what to read, what to write and how.</summary>
/// <param name="Input">The source file.</param>
/// <param name="Output">The work file to write; its extension picks the container.</param>
/// <param name="Codec"><c>hevc</c> or <c>h264</c>.</param>
/// <param name="Encoder">The encoder.</param>
/// <param name="BitDepth">The source's bits per sample, when known.</param>
/// <param name="Threads">FFmpeg's thread limit; 0 leaves it to FFmpeg.</param>
/// <param name="Marker">Written into the file's tags, so it's recognised as optimized wherever it goes.</param>
/// <param name="VideoOrdinal">Which of the source's video streams is the film, counting from 0: not always the first,
/// since cover art is a video stream too.</param>
/// <param name="Subtitles">Each subtitle track's codec, in order; null when not known.</param>
/// <param name="Quality">How much of the picture to keep, as <see cref="OptimizeSettings.Quality"/> says it.</param>
public sealed record OptimizeJob(
    string Input,
    string Output,
    string Codec,
    OptimizeEncoder Encoder,
    int? BitDepth,
    int Threads,
    string Marker,
    int VideoOrdinal = 0,
    IReadOnlyList<string>? Subtitles = null,
    string Quality = OptimizeSettings.Standard);

/// <summary>
/// Builds FFmpeg's arguments, as a list: never a shell string, so a file's name is only ever a file's name.
/// <para>
/// Adapted from the video path of Optimisarr's <c>FfmpegCommandBuilder</c>, its <c>EncoderQualityPolicy</c> and its
/// <c>DecodeHealthCheck</c> (GPL-3.0; see LICENSES/optimisarr.txt), keeping what its authors learned on real libraries:
/// every stream is copied and only the main video re-encoded (cover art routed through a hardware encoder aborts the
/// job), every frame is kept with its own timestamp, hardware encoders get quality headroom and NVENC an explicit
/// ceiling. Lumen leaves out what it doesn't offer (tone-mapping, cropping, scaling, audio re-encoding, hardware
/// decoding) and adds the <c>hvc1</c> tag Apple devices need to play HEVC in MP4.
/// </para>
/// </summary>
public static class OptimizeCommand
{
    /// <summary>The tag an optimized file carries (Matroska and MP4 both keep it).</summary>
    public const string MarkerKey = "lumen_optimized";

    /// <summary>Optimisarr's tag, honoured too: a file it optimized isn't done again.</summary>
    public const string OptimisarrMarkerKey = "optimisarr";

    /// <summary>How much lower (better) a hardware encoder's quality number is set than a software one's: their
    /// numbers aren't equivalent, and the margin keeps the picture on the safe side.</summary>
    public const int HardwareHeadroom = 4;

    /// <summary>What FFmpeg exits with when it finished but couldn't decode part of the source (see
    /// <c>-max_error_rate</c>): the new file would be missing those frames.</summary>
    public const int DamagedSourceExit = 69;

    /// <summary>
    /// NVENC with no ceiling applies a hidden one of its own (about 10 Mbps at 1080p); a very high explicit ceiling
    /// lifts it.
    /// </summary>
    private const string NvencUncappedMaxRate = "500000k";

    /// <summary>VideoToolbox gives a 12-frame GOP unless told otherwise; this is FFmpeg's usual default.</summary>
    private const string VideoToolboxKeyframes = "250";

    /// <summary>The most x265 takes from <c>-threads</c>, which sets how many frames it works on at once: told more,
    /// it refuses to start.</summary>
    private const int X265MostFrames = 16;

    /// <summary>Subtitle formats MP4 keeps as they are.</summary>
    private static readonly string[] Mp4Subtitles = ["mov_text", "dvd_subtitle"];

    /// <summary>Text subtitle formats FFmpeg can rewrite as MP4's own timed text.</summary>
    private static readonly string[] TextSubtitles = ["subrip", "srt", "ass", "ssa", "webvtt", "text"];

    /// <summary>
    /// The container a re-encode is written to: the source's own where it can hold the result, so the file keeps its
    /// name (a new extension is a new path to Jellyfin, Sonarr and Radarr). M4V and MOV become MP4, and anything else
    /// (AVI, MPEG-TS, WMV) becomes Matroska, which holds every kind of stream. A kept extension keeps its spelling.
    /// </summary>
    public static string OutputExtension(string sourcePath)
    {
        var extension = Path.GetExtension(sourcePath);
        return extension.ToLowerInvariant() switch
        {
            ".mkv" or ".mp4" => extension,
            ".m4v" or ".mov" => ".mp4",
            _ => ".mkv",
        };
    }

    public static bool IsMp4(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov";

    /// <summary>The quality number an encoder is given for a codec.</summary>
    public static int Quality(string codec, string quality, OptimizeEncoder encoder) =>
        Math.Max(0, OptimizeRules.Quality(codec, quality) - (encoder.Hardware ? HardwareHeadroom : 0));

    /// <summary>
    /// Why a file can't be re-encoded into the container it would get, when it can't: known before the encode, so
    /// hours aren't spent finding out. Null when it can.
    /// </summary>
    public static string? Unsupported(MediaFacts source, string output)
    {
        if (!IsMp4(output))
        {
            return null;
        }

        var odd = source.SubtitleCodecs.FirstOrDefault(c => !Mp4Subtitles.Contains(c, StringComparer.OrdinalIgnoreCase) && !TextSubtitles.Contains(c, StringComparer.OrdinalIgnoreCase));
        return odd is null ? null : $"It has subtitles in a format an MP4 can't keep ({odd}), so it was left as it is.";
    }

    public static IReadOnlyList<string> Build(OptimizeJob job)
    {
        var family = job.Encoder.Family;
        var mp4 = IsMp4(job.Output);
        var video = "v:" + job.VideoOrdinal.ToString(CultureInfo.InvariantCulture);

        // -progress writes newline-delimited key=value blocks to stdout, leaving stderr for warnings and errors.
        // A frame of the source that can't be decoded is a frame missing from the new file: with the rate at 0, FFmpeg
        // still runs to the end but exits with DamagedSourceExit instead of success.
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-max_error_rate", "0" };
        OptimizeEncoders.AppendDeviceInit(args, job.Encoder);

        // Regenerates missing or out-of-order timestamps so the file muxes cleanly; a no-op on a healthy source.
        args.AddRange(["-fflags", "+genpts", "-i", job.Input, "-map", "0"]);

        // Data streams (camera timecode, a chapter-title track) go: MP4 and Matroska can't hold them as they are, and
        // left in, FFmpeg fails before the first frame. Chapters themselves are kept by the container.
        args.AddRange(["-map", "-0:d"]);
        if (mp4)
        {
            // Nor can MP4 hold Matroska attachments.
            args.AddRange(["-map", "-0:t"]);
        }

        if (job.Threads > 0)
        {
            // After the input, so it limits the encoder: before it, it would only limit decoding.
            var threads = job.Encoder.Name == OptimizeEncoders.X265 ? Math.Min(job.Threads, X265MostFrames) : job.Threads;
            args.AddRange(["-threads", threads.ToString(CultureInfo.InvariantCulture)]);
        }

        // Copy everything, then re-encode only the main video: cover art and posters are extra video streams, and a
        // hardware encoder given one of those stills fails the whole job. The film is named by its place among the
        // video streams, since "v:0" is the cover when the cover comes first.
        args.AddRange(["-c", "copy"]);
        if (OptimizeEncoders.UploadFilter(family, job.BitDepth) is { } upload)
        {
            args.AddRange([$"-filter:{video}", upload]);
        }

        args.AddRange([$"-c:{video}", job.Encoder.Name]);
        AppendQuality(args, family, Quality(job.Codec, job.Quality, job.Encoder));
        if (job.Encoder.Name == OptimizeEncoders.X265)
        {
            // Closed captions carried inside the video (TV recordings, some discs) are dropped by x265 unless asked
            // for. x264, NVENC and VAAPI keep them by default; HEVC from Apple's encoder loses them and has no option
            // to keep them. An FFmpeg whose x265 has no such option only warns. The runner looks for them in what
            // any encoder made.
            args.AddRange([$"-a53cc:{video}", "1"]);
        }

        if (job.Encoder.Pool > 0)
        {
            // The limit is Jellyfin's as this file starts, which may not be what it was when the run did.
            var pool = job.Threads > 0 ? Math.Min(job.Threads, job.Encoder.Pool) : job.Encoder.Pool;
            args.AddRange(["-x265-params", "pools=" + pool.ToString(CultureInfo.InvariantCulture)]);
        }

        if (family == EncoderFamily.VideoToolbox)
        {
            args.AddRange(["-g", VideoToolboxKeyframes]);
        }

        if (mp4 && job.Codec == OptimizeSettings.Hevc)
        {
            args.AddRange([$"-tag:{video}", "hvc1"]);
        }

        // Every frame the source has, each with its own timestamp: FFmpeg's default drops frames whose timestamps
        // collide, even on sources that look constant-rate, and its default timebase rounds fractional rates.
        args.AddRange(["-fps_mode", "passthrough", $"-enc_time_base:{video}", "demux"]);

        // Matroska keeps subtitles as they are. MP4 keeps its own two kinds and can't hold SubRip and the like as
        // they are: its timed text is the nearest.
        args.AddRange(["-c:a", "copy"]);
        if (!mp4)
        {
            args.AddRange(["-c:s", "copy"]);
        }
        else if (job.Subtitles is null)
        {
            args.AddRange(["-c:s", "mov_text"]);
        }
        else
        {
            for (var i = 0; i < job.Subtitles.Count; i++)
            {
                var keep = Mp4Subtitles.Contains(job.Subtitles[i], StringComparer.OrdinalIgnoreCase);
                args.AddRange(["-c:s:" + i.ToString(CultureInfo.InvariantCulture), keep ? "copy" : "mov_text"]);
            }
        }

        args.AddRange(["-metadata", $"{MarkerKey}={job.Marker}"]);
        if (mp4)
        {
            // The MP4 muxer drops tags it doesn't know unless told to keep them.
            args.AddRange(["-movflags", "use_metadata_tags"]);
        }

        args.Add(job.Output);
        return args;
    }

    /// <summary>
    /// A full decode of a file to nowhere: at <c>-v error</c> FFmpeg prints a line for each corrupt frame or unreadable
    /// packet, so silence means the file plays through.
    /// </summary>
    public static IReadOnlyList<string> DecodeCheck(string path) =>
    [
        "-hide_banner", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:1",
        "-i", path,
        "-map", "0:V?", "-map", "0:a?",
        "-fps_mode:v", "passthrough", "-enc_time_base:v", "demux",

        // The null muxer needs no interleaving buffer; without this a 4K file whose audio and video packets sit seconds
        // apart buffers gigabytes of decoded frames. 1 microsecond, because 0 means unlimited.
        "-max_interleave_delta", "1",
        "-f", "null", "-",
    ];

    /// <summary>
    /// Counts one video stream's packets, which reads the file through without decoding it. A Matroska file keeps no
    /// frame count, and without one there is nothing to hold the new file's frames against.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="videoOrdinal">Which of its video streams, cover art counted.</param>
    public static IReadOnlyList<string> CountFrames(string path, int videoOrdinal) =>
    [
        "-v", "error", "-select_streams", "v:" + videoOrdinal.ToString(CultureInfo.InvariantCulture),
        "-count_packets", "-show_entries", "stream=nb_read_packets", "-print_format", "json", path,
    ];

    /// <summary>
    /// Has ffprobe print a line for each picture of a file's video with what it carries beside itself: closed captions of
    /// TV recordings travel there and not in a track of their own, so nothing else ffprobe says shows them.
    /// <see cref="OptimizeCaptions"/> reads the lines.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="videoOrdinal">Which of its video streams, cover art counted.</param>
    /// <param name="stretches">The parts of it to look at; null for all of it.</param>
    /// <remarks>Pictures ahead of the first whole one count too (<c>showall</c>): a recording can go longer between two
    /// of those than a stretch lasts, and would otherwise show nothing. The time is the one FFmpeg works out: H.264 in
    /// AVI has none of its own.</remarks>
    public static IReadOnlyList<string> LookForCaptions(string path, int videoOrdinal, IReadOnlyList<(double From, double To)>? stretches) =>
    [
        "-v", "error", "-flags2", "+showall",
        "-select_streams", "v:" + videoOrdinal.ToString(CultureInfo.InvariantCulture),
        .. stretches is null
            ? Array.Empty<string>()
            : ["-read_intervals", string.Join(',', stretches.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.From:0.###}%{s.To:0.###}")))],
        "-show_frames", "-show_entries", "frame=best_effort_timestamp_time:frame_side_data=side_data_type", "-print_format", "compact", path,
    ];

    /// <summary>The few seconds of a file looked at for closed captions, spread over it: a recording can begin or end
    /// without any, or have none through an advert. In whole milliseconds, as ffprobe is given them.</summary>
    /// <param name="facts">The file the places are measured on.</param>
    /// <param name="start">The time the file they're looked for in starts at: the same moments of a new file, which
    /// needn't start where the original does.</param>
    public static IReadOnlyList<(double From, double To)> CaptionStretches(MediaFacts facts, double start)
    {
        const double Length = 2;
        var whole = facts.Seconds ?? facts.VideoSeconds ?? 0;
        double[] places = [0.1, 0.3, 0.5, 0.7, 0.9];
        return whole <= places.Length * Length
            ? [At(0, Math.Max(whole, Length))]
            : [.. places.Select(p => At(whole * p, Length))];

        (double From, double To) At(double offset, double length) => (Math.Round(start + offset, 3), Math.Round(start + offset + length, 3));
    }

    /// <summary>What ffprobe is asked for: the container and every stream, as JSON.</summary>
    public static IReadOnlyList<string> Probe(string path) =>
        ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path];

    /// <summary>One quality knob per family: software encoders take <c>-crf</c>, and each hardware family names
    /// constant quality its own way and rejects the others'.</summary>
    private static void AppendQuality(List<string> args, EncoderFamily family, int quality)
    {
        var q = quality.ToString(CultureInfo.InvariantCulture);
        switch (family)
        {
            case EncoderFamily.Nvenc:
                args.AddRange(["-rc", "vbr", "-cq", q, "-b:v", "0", "-maxrate", NvencUncappedMaxRate]);
                break;
            case EncoderFamily.Qsv:
                args.AddRange(["-global_quality", q]);
                break;
            case EncoderFamily.Vaapi:
                args.AddRange(["-rc_mode", "CQP", "-qp", q]);
                break;
            case EncoderFamily.Amf:
                args.AddRange(["-rc", "cqp", "-qp_i", q, "-qp_p", q]);
                break;
            case EncoderFamily.VideoToolbox:
                // Apple's scale runs 1–100 with higher better, the other way round. The offset is measured, on real
                // films by VMAF: it puts the picture close to the processor's. More takes most of the saving.
                args.AddRange(["-q:v", Math.Clamp(105 - (2 * quality), 1, 100).ToString(CultureInfo.InvariantCulture)]);
                break;
            default:
                args.AddRange(["-crf", q]);
                break;
        }
    }
}
