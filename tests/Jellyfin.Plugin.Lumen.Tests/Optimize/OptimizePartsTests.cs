using System.Globalization;
using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>The pure pieces: FFmpeg's arguments, the encoder choice, the progress and probe readers, and the paths.</summary>
public class OptimizePartsTests
{
    private static readonly OptimizeSettings InLibrary = new(true, "hevc", "auto", 0, "library", null);
    private static readonly OptimizeSettings InFolder = new(true, "hevc", "auto", 0, "folder", "/srv/optimized");

    // The command.
    [Fact]
    public void ASoftwareHevcEncode_CopiesEverythingButTheMainVideo()
    {
        var args = OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/.lumen/work/a.mkv", "hevc", new OptimizeEncoder("libx265"), 8, 0, "hevc"));

        Assert.Equal(
            [
                "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-max_error_rate", "0",
                "-fflags", "+genpts", "-i", "/m/in.mkv", "-map", "0", "-map", "-0:d",
                "-c", "copy", "-c:v:0", "libx265", "-crf", "24", "-a53cc:v:0", "1",
                "-fps_mode", "passthrough", "-enc_time_base:v:0", "demux",
                "-c:a", "copy", "-c:s", "copy",
                "-metadata", "lumen_optimized=hevc",
                "/m/.lumen/work/a.mkv",
            ],
            args);
    }

    [Fact]
    public void AnMp4_DropsWhatItCannotHold_AndTagsHevcForAppleDevices()
    {
        var args = OptimizeCommand.Build(new OptimizeJob("/m/in.mp4", "/m/out.mp4", "hevc", new OptimizeEncoder("libx265"), 8, 4, "hevc")).ToList();

        // After the input, where it limits the encoder: before it, it would only limit decoding.
        Assert.Equal("4", args[args.IndexOf("-threads") + 1]);
        Assert.True(args.IndexOf("-threads") > args.IndexOf("-i"));
        Assert.Contains("-0:t", args);
        Assert.Contains("-0:d", args);
        Assert.Equal("hvc1", args[args.IndexOf("-tag:v:0") + 1]);
        Assert.Equal("mov_text", args[args.IndexOf("-c:s") + 1]);
        Assert.Equal("use_metadata_tags", args[args.IndexOf("-movflags") + 1]);
        Assert.Equal("/m/out.mp4", args[^1]);
    }

    [Fact]
    public void H264_GetsItsOwnQuality_AndNoHevcTag()
    {
        var args = OptimizeCommand.Build(new OptimizeJob("/m/in.mp4", "/m/out.mp4", "h264", new OptimizeEncoder("libx264"), 8, 0, "h264")).ToList();

        Assert.Equal("20", args[args.IndexOf("-crf") + 1]);
        Assert.DoesNotContain("-tag:v:0", args);
    }

    [Theory]
    [InlineData("libx265", "hevc", true)]
    [InlineData("libx264", "h264", false)]
    [InlineData("hevc_vaapi", "hevc", false)]
    public void CaptionsInsideTheVideo_AreAskedForOnlyOfX265(string encoder, string codec, bool asked)
    {
        // The film is the second video stream here, after a cover.
        var args = string.Join(' ', OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", codec, new OptimizeEncoder(encoder), 8, 0, codec, VideoOrdinal: 1)));

        Assert.Equal(asked, args.Contains("-a53cc:v:1 1", StringComparison.Ordinal));
        Assert.Equal(asked, args.Contains("a53cc", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("hevc_nvenc", "-rc vbr -cq 20 -b:v 0 -maxrate 500000k")]
    [InlineData("hevc_qsv", "-global_quality 20")]
    [InlineData("hevc_vaapi", "-rc_mode CQP -qp 20")]
    [InlineData("hevc_amf", "-rc cqp -qp_i 20 -qp_p 20")]
    [InlineData("hevc_videotoolbox", "-q:v 65 -g 250")]
    public void EachGraphicsCardFamily_IsAskedForQualityItsOwnWay_WithHeadroom(string encoder, string expected)
    {
        var args = string.Join(' ', OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", "hevc", new OptimizeEncoder(encoder), 8, 0, "hevc")));

        Assert.Contains($"-c:v:0 {encoder} {expected}", args, StringComparison.Ordinal);
        Assert.DoesNotContain("-crf", args, StringComparison.Ordinal);

        // Neither container holds a data stream, and a hardware encoder can abort on one.
        Assert.Contains("-map -0:d", args, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("libx265", OptimizeSettings.Higher, "-crf 22")]
    [InlineData("libx265", OptimizeSettings.Highest, "-crf 20")]
    [InlineData("hevc_nvenc", OptimizeSettings.Higher, "-cq 18")]
    [InlineData("hevc_nvenc", OptimizeSettings.Highest, "-cq 16")]
    [InlineData("hevc_videotoolbox", OptimizeSettings.Higher, "-q:v 69")]
    [InlineData("hevc_videotoolbox", OptimizeSettings.Highest, "-q:v 73")]
    public void ABetterQuality_ReachesEveryKindOfEncoder(string encoder, string quality, string expected)
    {
        var args = string.Join(' ', OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", "hevc", new OptimizeEncoder(encoder), 8, 0, "hevc", Quality: quality)));

        Assert.Contains($" {expected} ", args, StringComparison.Ordinal);
    }

    [Fact]
    public void AppleH264_HasItsOwnQuality()
    {
        var args = string.Join(' ', OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", "h264", new OptimizeEncoder("h264_videotoolbox"), 8, 0, "h264")));

        Assert.Contains("-c:v:0 h264_videotoolbox -q:v 73 -g 250", args, StringComparison.Ordinal);
    }

    [Fact]
    public void Vaapi_NamesItsDevice_AndUploadsFramesAtTheSourcesDepth()
    {
        var eight = string.Join(' ', OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", "hevc", new OptimizeEncoder("hevc_vaapi", "/dev/dri/renderD129"), 8, 0, "hevc")));
        var ten = string.Join(' ', OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", "hevc", new OptimizeEncoder("hevc_vaapi"), 10, 0, "hevc")));

        Assert.Contains("-vaapi_device /dev/dri/renderD129 -fflags", eight, StringComparison.Ordinal);
        Assert.Contains("-filter:v:0 format=nv12,hwupload", eight, StringComparison.Ordinal);
        Assert.Contains("-vaapi_device /dev/dri/renderD128", ten, StringComparison.Ordinal);
        Assert.Contains("-filter:v:0 format=p010le,hwupload", ten, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/m/Heat.mkv", ".mkv")]
    [InlineData("/m/Heat.MKV", ".MKV")]
    [InlineData("/m/Heat.mp4", ".mp4")]
    [InlineData("/m/Heat.m4v", ".mp4")]
    [InlineData("/m/Heat.mov", ".mp4")]
    [InlineData("/m/Heat.avi", ".mkv")]
    [InlineData("/m/Heat.ts", ".mkv")]
    [InlineData("/m/Heat", ".mkv")]
    public void TheContainer_IsKeptWhereItCanHoldTheResult(string source, string extension)
    {
        Assert.Equal(extension, OptimizeCommand.OutputExtension(source));
    }

    [Fact]
    public void TheDecodeCheck_ReadsTheWholeFileToNowhere()
    {
        var args = OptimizeCommand.DecodeCheck("/m/out.mkv").ToList();

        Assert.Equal("/m/out.mkv", args[args.IndexOf("-i") + 1]);
        Assert.Equal(["-f", "null", "-"], args.TakeLast(3));
        Assert.Equal("error", args[args.IndexOf("-v") + 1]);
    }

    // The encoder.
    [Theory]
    [InlineData("nvenc", "hevc_nvenc")]
    [InlineData("NVENC", "hevc_nvenc")]
    [InlineData("qsv", "hevc_qsv")]
    [InlineData("vaapi", "hevc_vaapi")]
    [InlineData("amf", "hevc_amf")]
    [InlineData("videotoolbox", "hevc_videotoolbox")]
    [InlineData("v4l2m2m", null)]
    [InlineData("rkmpp", null)]
    [InlineData("none", null)]
    [InlineData(null, null)]
    public void TheGraphicsCardEncoder_FollowsJellyfinsOwnSetting(string? acceleration, string? expected)
    {
        Assert.Equal(expected, OptimizeEncoders.Hardware("hevc", acceleration)?.Name);
    }

    [Fact]
    public void Automatic_PrefersAWorkingGraphicsCard_AndKeepsTheProcessorInReserve()
    {
        var card = new OptimizeEncoder("h264_qsv");

        var works = OptimizeEncoders.Choose("h264", "auto", card, true, true);
        var broken = OptimizeEncoders.Choose("h264", "auto", card, false, true);
        var none = OptimizeEncoders.Choose("h264", "auto", null, false, true);
        var nothing = OptimizeEncoders.Choose("h264", "auto", card, false, false);

        Assert.Equal(new EncoderChoice(card, new OptimizeEncoder("libx264"), null), works);
        Assert.Equal(new EncoderChoice(new OptimizeEncoder("libx264"), null, null), broken);
        Assert.Equal(broken, none);
        Assert.Null(nothing.Encoder);
        Assert.NotNull(nothing.Problem);
    }

    [Fact]
    public void GraphicsCardOnly_AndProcessorOnly_MeanOnlyThat()
    {
        var card = new OptimizeEncoder("hevc_nvenc");

        Assert.Equal(new EncoderChoice(card, null, null), OptimizeEncoders.Choose("hevc", "hardware", card, true, true));
        Assert.Null(OptimizeEncoders.Choose("hevc", "hardware", card, false, true).Encoder);
        Assert.Contains("hardware acceleration", OptimizeEncoders.Choose("hevc", "hardware", null, false, true).Problem, StringComparison.Ordinal);
        Assert.Equal(new EncoderChoice(new OptimizeEncoder("libx265"), null, null), OptimizeEncoders.Choose("hevc", "software", card, true, true));
        Assert.Null(OptimizeEncoders.Choose("hevc", "software", card, true, false).Encoder);
    }

    [Fact]
    public void TheEncoderTest_IsAFewBlackFramesToNowhere()
    {
        var args = string.Join(' ', OptimizeEncoders.ProbeCommand(new OptimizeEncoder("hevc_vaapi")));

        Assert.Contains("-vaapi_device /dev/dri/renderD128", args, StringComparison.Ordinal);
        Assert.Contains("-f lavfi -i color=c=black", args, StringComparison.Ordinal);
        Assert.EndsWith("-c:v hevc_vaapi -f null -", args, StringComparison.Ordinal);
    }

    // Progress.
    [Fact]
    public void Progress_IsReadAtTheEndOfEachBlock_AndNeverCarriedOver()
    {
        var progress = new OptimizeProgress();

        Assert.Null(progress.Read("frame=100"));
        Assert.Null(progress.Read("out_time_us=61500000"));
        Assert.Null(progress.Read("out_time=00:01:01.500000"));
        Assert.Equal(61.5, progress.Read("progress=continue"));

        // A block with no position reports none, rather than the last block's.
        Assert.Null(progress.Read("frame=200"));
        Assert.Null(progress.Read("progress=continue"));

        Assert.Null(progress.Read("out_time_ms=120000000"));
        Assert.Equal(120, progress.Read("progress=end"));
    }

    [Theory]
    [InlineData("out_time=N/A")]
    [InlineData("out_time_us=-5")]
    [InlineData("out_time_us=abc")]
    [InlineData("garbage")]
    [InlineData("")]
    public void MalformedProgress_IsIgnored(string line)
    {
        var progress = new OptimizeProgress();

        Assert.Null(progress.Read(line));
        Assert.Null(progress.Read("progress=continue"));
    }

    // The probe.
    [Fact]
    public void Probe_ReadsTheMainVideo_NotTheCoverArt()
    {
        const string Json = """
            {"streams":[
              {"codec_type":"video","codec_name":"mjpeg","width":600,"height":900,"disposition":{"attached_pic":1}},
              {"codec_type":"video","codec_name":"hevc","width":3840,"height":2160,"pix_fmt":"yuv420p10le","disposition":{"attached_pic":0}},
              {"codec_type":"audio","codec_name":"truehd"},{"codec_type":"audio","codec_name":"ac3"},
              {"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle"},
              {"codec_type":"attachment","codec_name":"ttf"}],
             "format":{"duration":"7265.123000","tags":{"title":"Heat","LUMEN_OPTIMIZED":"hevc"}}}
            """;

        var facts = OptimizeProbe.Parse(Json)!;

        Assert.Equal(new MediaFacts(7265.123, "hevc", 3840, 2160, 10, facts.AudioCodecs, 1, true) { VideoOrdinal = 1, SubtitleCodecs = facts.SubtitleCodecs }, facts);
        Assert.Equal(["truehd", "ac3"], facts.AudioCodecs);
        Assert.Equal(["hdmv_pgs_subtitle"], facts.SubtitleCodecs);
    }

    [Fact]
    public void TheFilm_IsNamedByItsPlaceAmongTheVideoStreams_WhenTheCoverComesFirst()
    {
        // FFmpeg's "v:0" is the first video stream of any kind, cover art included.
        var job = new OptimizeJob("/m/in.mp4", "/m/out.mp4", "hevc", new OptimizeEncoder("hevc_vaapi"), 8, 0, "hevc", VideoOrdinal: 1);

        var args = string.Join(' ', OptimizeCommand.Build(job));

        Assert.Contains("-c:v:1 hevc_vaapi", args, StringComparison.Ordinal);
        Assert.Contains("-filter:v:1 ", args, StringComparison.Ordinal);
        Assert.Contains("-tag:v:1 hvc1", args, StringComparison.Ordinal);
        Assert.Contains("-enc_time_base:v:1 demux", args, StringComparison.Ordinal);
        Assert.DoesNotContain("v:0", args, StringComparison.Ordinal);
    }

    [Fact]
    public void AnMp4_KeepsItsOwnSubtitleKinds_AndRewritesTextOnes()
    {
        var job = new OptimizeJob("/m/in.mp4", "/m/out.mp4", "hevc", new OptimizeEncoder("libx265"), 8, 0, "hevc", Subtitles: ["mov_text", "subrip", "dvd_subtitle"]);

        var args = string.Join(' ', OptimizeCommand.Build(job));

        Assert.Contains("-c:s:0 copy -c:s:1 mov_text -c:s:2 copy", args, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/m/out.mp4", "hdmv_pgs_subtitle", true)]
    [InlineData("/m/out.mp4", "dvd_subtitle", false)]
    [InlineData("/m/out.mp4", "subrip", false)]
    [InlineData("/m/out.mkv", "hdmv_pgs_subtitle", false)]
    public void SubtitlesAnMp4CannotKeep_AreKnownBeforeTheEncode(string output, string subtitle, bool refused)
    {
        var source = new MediaFacts(120, "h264", 1920, 1080, 8, ["aac"], 1, false) { SubtitleCodecs = [subtitle] };

        Assert.Equal(refused, OptimizeCommand.Unsupported(source, output) is not null);
    }

    [Theory]
    [InlineData("\"field_order\":\"progressive\"", "matroska,webm", false, false, false)]
    [InlineData("\"field_order\":\"tt\"", "matroska,webm", true, false, false)]
    [InlineData("\"field_order\":\"bt\"", "avi", true, false, false)]
    [InlineData("\"field_order\":\"unknown\"", "mov,mp4,m4a,3gp,3g2,mj2", false, false, false)]
    [InlineData("\"color_transfer\":\"smpte2084\"", "matroska,webm", false, true, false)]
    [InlineData("\"color_transfer\":\"arib-std-b67\"", "matroska,webm", false, true, false)]
    [InlineData("\"color_transfer\":\"bt709\"", "matroska,webm", false, false, false)]
    [InlineData("\"side_data_list\":[{\"side_data_type\":\"DOVI configuration record\"}]", "matroska,webm", false, true, false)]
    [InlineData("\"side_data_list\":[{\"side_data_type\":\"Mastering display metadata\"}]", "matroska,webm", false, true, false)]
    [InlineData("\"side_data_list\":[{\"side_data_type\":\"Display Matrix\"}]", "matroska,webm", false, false, false)]
    [InlineData("\"field_order\":\"progressive\"", "mpeg", false, false, true)]
    [InlineData("\"field_order\":\"progressive\"", "mpegts", false, false, false)]
    public void Probe_ReadsWhatMakesAFileUnfit_FromTheFileItself(string field, string format, bool interlaced, bool hdr, bool programStream)
    {
        var json = "{\"streams\":[{\"codec_type\":\"video\",\"codec_name\":\"h264\",\"width\":1280,\"height\":720," + field + "}],"
            + "\"format\":{\"duration\":\"62.0\",\"format_name\":\"" + format + "\"}}";

        var facts = OptimizeProbe.Parse(json)!;

        Assert.Equal((interlaced, hdr, programStream), (facts.Interlaced, facts.Hdr, facts.ProgramStream));
    }

    [Theory]
    [InlineData("{\"programs\":[],\"streams\":[{\"nb_read_packets\":\"172800\"}]}", 172800L)]
    [InlineData("{\"streams\":[{\"nb_read_packets\":\"0\"}]}", null)]
    [InlineData("{\"streams\":[]}", null)]
    [InlineData("{\"streams\":[{\"nb_read_packets\":\"5\"},{\"nb_read_packets\":\"6\"}]}", null)]
    [InlineData("not json", null)]
    public void Packets_ReadsTheOneStreamsCount_OrNothing(string json, long? packets)
    {
        Assert.Equal(packets, OptimizeProbe.Packets(json));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void CountFrames_CountsTheVideoStreamItIsGiven_AndNoOther(int ordinal)
    {
        var args = OptimizeCommand.CountFrames("/media/Heat (1995).mkv", ordinal).ToList();

        Assert.Equal($"v:{ordinal}", args[args.IndexOf("-select_streams") + 1]);
        Assert.Contains("-count_packets", args);
        Assert.Single(args, a => a == "-select_streams");
        Assert.Equal("stream=nb_read_packets", args[args.IndexOf("-show_entries") + 1]);
        Assert.Equal("json", args[args.IndexOf("-print_format") + 1]);
        Assert.Equal("/media/Heat (1995).mkv", args[^1]);
    }

    [Fact]
    public void Probe_ReadsTheVideosOwnLength_WhereTheContainerGivesOne()
    {
        const string Mp4 = """
            {"streams":[{"codec_type":"video","codec_name":"h264","width":1280,"height":720,"duration":"61.500000","nb_frames":"1476"}],
             "format":{"duration":"62.000000"}}
            """;
        const string Matroska = """
            {"streams":[{"codec_type":"video","codec_name":"hevc","width":1280,"height":720,"tags":{"DURATION":"00:01:01.500000000"}}],
             "format":{"duration":"62.000000"}}
            """;

        var mp4 = OptimizeProbe.Parse(Mp4)!;
        var matroska = OptimizeProbe.Parse(Matroska)!;

        Assert.Equal((61.5, 1476L), (mp4.VideoSeconds, mp4.VideoFrames));
        Assert.Equal((61.5, null), (matroska.VideoSeconds, matroska.VideoFrames));
    }

    // What FFmpeg really prints: with a cover among the streams it gives no position at all, and with sparse subtitles
    // one that's far behind the video.
    [Theory]
    [InlineData("out_time=N/A", "frame=600", 100d, 2400d, 0.25)]
    [InlineData("out_time=00:00:02.000000", "frame=600", 100d, 2400d, 0.25)]
    [InlineData("out_time=00:00:50.000000", "frame=600", 100d, 2400d, 0.5)]
    [InlineData("out_time=00:00:50.000000", "frame=600", 100d, null, 0.5)]
    [InlineData("out_time=00:00:50.000000", "frame=600", null, 2400d, 0.25)]
    [InlineData("out_time=N/A", "frame=2500", 100d, 2400d, 1d)]
    [InlineData("out_time=N/A", "frame=0", 100d, 2400d, 0d)]
    [InlineData("out_time=N/A", "frame=600", 100d, null, null)]
    [InlineData("out_time=N/A", "frame=N/A", 100d, 2400d, null)]
    public void AnEncodesShare_IsTheFurtherOfItsPositionAndItsFrames(string position, string frame, double? seconds, double? frames, double? share)
    {
        var progress = new OptimizeProgress();

        Assert.Null(progress.ReadShare(frame, seconds, frames));
        Assert.Null(progress.ReadShare(position, seconds, frames));
        Assert.Equal(share, progress.ReadShare("progress=continue", seconds, frames));
        Assert.Null(progress.ReadShare(frame, seconds, frames));
    }

    // x265 alone refuses to start when told more than 16.
    [Theory]
    [InlineData("libx265", "16")]
    [InlineData("libx264", "64")]
    [InlineData("hevc_nvenc", "64")]
    public void TheLimitOnThreads_IsHeldDownForX265Alone(string encoder, string threads)
    {
        var args = OptimizeCommand.Build(new OptimizeJob("/m/in.mkv", "/m/out.mkv", "hevc", new OptimizeEncoder(encoder), 8, 64, "hevc")).ToList();

        Assert.Equal(threads, args[args.IndexOf("-threads") + 1]);
    }

    // Halfway by the clock, a file that says 12 frames a second and has 24 has used up the frames it said it had.
    [Fact]
    public void AnEncodesShare_GoesByItsPosition_OnceItsFramesRunPastTheirTotal()
    {
        var progress = new OptimizeProgress();

        Assert.Equal([0.5, 1, 1, 0.52, 0.75], Shares(progress, 100, 1200, ("25", "600"), ("50", "1200"), ("51", "1224"), ("52", "1248"), ("75", "1800")));
    }

    [Fact]
    public void AnEncodesShare_NeverGoesBack_WhenABlockLeavesItsPositionOut()
    {
        var progress = new OptimizeProgress();

        Assert.Equal([0.5, 0.5, 0.6], Shares(progress, 100, 2400, ("50", "600"), ("N/A", "624"), ("60", "648")));
    }

    [Fact]
    public void AnEncodesShare_StaysFull_WhenItsFramesRunOverAndThereIsNoPosition()
    {
        var progress = new OptimizeProgress();

        Assert.Equal([1, 1], Shares(progress, 100, 1200, ("N/A", "1200"), ("N/A", "1800")));
    }

    [Theory]
    [InlineData("24000/1001", 23.976)]
    [InlineData("25/1", 25d)]
    [InlineData("0/0", null)]
    [InlineData("25", null)]
    [InlineData("x/1", null)]
    public void Probe_ReadsTheVideosFrameRate(string rate, double? expected)
    {
        var facts = OptimizeProbe.Parse(FakeTools.Json("h264", rate: rate))!;

        Assert.Equal(expected, facts.FrameRate is { } r ? Math.Round(r, 3) : null);
    }

    [Fact]
    public void Progress_CountsTheFramesOfEachWholeBlock()
    {
        var progress = new OptimizeProgress();

        Assert.Null(progress.Frames);
        foreach (var line in new[] { "frame=120", "out_time_us=5000000", "progress=continue", "frame=250" })
        {
            progress.Read(line);
        }

        Assert.Equal(120, progress.Frames);
        progress.Read("progress=end");
        Assert.Equal(250, progress.Frames);
    }

    [Theory]
    [InlineData("/", "/movies/Heat.mkv", true)]
    [InlineData("/", "/", false)]
    [InlineData("/media", "/media/Heat.mkv", true)]
    [InlineData("/media", "/mediaserver/Heat.mkv", false)]
    [InlineData("/media", "/media", false)]
    public void AFile_IsUnderAFolder_EvenWhenThatFolderIsTheDrivesRoot(string folder, string path, bool under)
    {
        Assert.Equal(under, OptimizePaths.Under(path, folder));
    }

    [Fact]
    public void Probe_HonoursOptimisarrsMark_AndNoMarkIsNoMark()
    {
        Assert.True(OptimizeProbe.Parse("""{"streams":[],"format":{"tags":{"optimisarr":"1"}}}""")!.Marked);
        Assert.False(OptimizeProbe.Parse("""{"streams":[],"format":{"tags":{"title":"x"}}}""")!.Marked);
        Assert.False(OptimizeProbe.Parse("""{"streams":[]}""")!.Marked);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"streams\":5}")]
    public void Probe_OfSomethingElse_IsNothing(string json)
    {
        Assert.Null(OptimizeProbe.Parse(json));
    }

    [Theory]
    [InlineData("yuv420p", null, 8)]
    [InlineData("yuv420p10le", null, 10)]
    [InlineData("yuv422p12be", null, 12)]
    [InlineData("p010le", null, 10)]
    [InlineData("yuv420p", 10, 10)]
    [InlineData(null, null, null)]
    public void BitDepth_ComesFromFfprobesCount_OrThePixelFormatsName(string? pixelFormat, int? raw, int? expected)
    {
        Assert.Equal(expected, OptimizeProbe.Depth(pixelFormat, raw));
    }

    // The paths.
    [Fact]
    public void InTheLibrary_EverythingOfLumensStaysInOneHiddenFolderOfThatLibrary()
    {
        var plan = OptimizePaths.Plan("/media/movies/Heat (1995)/Heat.mkv", ["/media/shows", "/media/movies/"], InLibrary, "abc")!;

        Assert.Equal(
            new OptimizePlan(
                "/media/movies/Heat (1995)/Heat.mkv",
                "/media/movies/.lumen/work/abc.mkv",
                "/media/movies/Heat (1995)/Heat.mkv",
                "/media/movies/.lumen/originals/Heat (1995)/Heat.mkv",
                "/media/movies/.lumen"),
            plan);
    }

    [Fact]
    public void InAnotherFolder_EachLibraryFolderGetsItsOwn_AndThereIsNoOriginalToMove()
    {
        var plan = OptimizePaths.Plan("/media/movies/Heat (1995)/Heat.avi", ["/media/movies"], InFolder, "abc")!;

        Assert.Equal(
            new OptimizePlan(
                "/media/movies/Heat (1995)/Heat.avi",
                "/srv/optimized/.lumen/work/abc.mkv",
                "/srv/optimized/movies/Heat (1995)/Heat.mkv",
                null,
                "/srv/optimized/.lumen"),
            plan);
    }

    [Theory]
    [InlineData("/elsewhere/Heat.mkv")]
    [InlineData("/media/movies")]
    [InlineData("/media/movies2/Heat.mkv")]
    [InlineData("/media/movies/.lumen/originals/Heat.mkv")]
    [InlineData("/media/movies/.lumen/work/abc.mkv")]
    [InlineData("Heat.mkv")]
    public void AFileOutsideTheLibraries_OrOneOfLumensOwn_HasNoPlan(string source)
    {
        Assert.Null(OptimizePaths.Plan(source, ["/media/movies"], InLibrary, "abc"));
    }

    [Fact]
    public void AFolderThatWouldPutTheNewFileOnTheOriginal_HasNoPlan()
    {
        var onto = InFolder with { Folder = "/media" };

        Assert.Null(OptimizePaths.Plan("/media/movies/Heat.mkv", ["/media/movies"], onto, "abc"));
        Assert.Null(OptimizePaths.Plan("/media/movies/Heat.mkv", ["/media/movies"], InFolder with { Folder = "relative" }, "abc"));
    }

    [Fact]
    public void NestedLibraryFolders_UseTheDeepest()
    {
        Assert.Equal("/media/movies/4k", OptimizePaths.Root("/media/movies/4k/Heat.mkv", ["/media/movies", "/media/movies/4k"]));
    }

    private static double[] Shares(OptimizeProgress progress, double seconds, double frames, params (string Second, string Frame)[] blocks) =>
        [.. blocks.Select(b =>
        {
            progress.ReadShare($"frame={b.Frame}", seconds, frames);
            progress.ReadShare(b.Second == "N/A" ? "out_time=N/A" : $"out_time={TimeSpan.FromSeconds(int.Parse(b.Second, CultureInfo.InvariantCulture)):c}", seconds, frames);
            return Math.Round(progress.ReadShare("progress=continue", seconds, frames)!.Value, 4);
        })];
}
