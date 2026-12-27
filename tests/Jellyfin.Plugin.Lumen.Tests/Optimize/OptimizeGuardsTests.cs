using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>
/// The guards around a run: what stops a file before it's encoded, what stops a new file being used, and what an admin
/// can still do when a run was interrupted, the optimizer is turned off, or two requests arrive at once. FFmpeg is
/// faked and the files are made up; each test ends by looking at where the original's bytes are.
/// </summary>
public sealed class OptimizeGuardsTests : IDisposable
{
    private static readonly MediaFacts Source = new(7200, "h264", 1920, 1080, 8, ["eac3"], 1, false);
    private static readonly MediaFacts Good = Source with { VideoCodec = "hevc", Marked = true };

    private readonly OptimizeHarness _h = new();
    private readonly Progress _progress = new();

    private static EncoderChoice Card { get; } = new(new OptimizeEncoder("hevc_nvenc"), new OptimizeEncoder("libx265"), null);

    public void Dispose()
    {
        OptimizeFiles.MoveForTests.Value = null;
        _h.Dispose();
    }

    // The picture must run as long as it did: to within a couple of seconds, however long the film.
    [Theory]
    [InlineData(7200.0, 7200.0, true)]
    [InlineData(7200.0, 7198.5, true)]
    [InlineData(7200.0, 7197.0, false)]
    [InlineData(7200.0, 7150.0, false)]
    [InlineData(7200.0, 3600.0, false)]
    [InlineData(7200.0, 7300.0, true)]
    [InlineData(null, 7196.0, true)]
    [InlineData(null, 7190.0, false)]
    [InlineData(null, 7100.0, false)]
    public void VideoThatStopsEarly_FailsEvenWhenTheFileRunsItsFullTime(double? was, double now, bool passes)
    {
        // Copied audio keeps the whole file's running time up, so that check alone passes here.
        var checks = OptimizeVerifier.Check(Source with { VideoSeconds = was }, Good with { VideoSeconds = now }, "hevc", 0);

        Assert.True(checks.Single(c => c.Name == "Duration").Passed);
        Assert.Equal(passes, checks.Single(c => c.Name == "Video length").Passed);
    }

    [Theory]
    [InlineData(172800L, true)]
    [InlineData(172760L, true)]
    [InlineData(172700L, false)]
    [InlineData(170000L, false)]
    [InlineData(180000L, true)]
    public void MissingFrames_Fail(long decoded, bool passes)
    {
        // About two seconds' worth at most, though a tenth of a percent of this film would be 172 frames.
        var checks = OptimizeVerifier.Check(Source with { VideoFrames = 172800 }, Good, "hevc", 0, decoded);

        Assert.Equal(passes, checks.Single(c => c.Name == "Video length").Passed);
    }

    [Fact]
    public void AShortClip_IsAllowedAFewFramesAndHalfASecond_NoMore()
    {
        var clip = Source with { Seconds = 10, VideoSeconds = 10, VideoFrames = 240 };
        bool Passes(double seconds, long frames) =>
            OptimizeVerifier.Check(clip, Good with { Seconds = 10, VideoSeconds = seconds }, "hevc", 0, frames).Single(c => c.Name == "Video length").Passed;

        Assert.True(Passes(9.6, 235));
        Assert.False(Passes(9.6, 234));
        Assert.False(Passes(9.4, 240));
    }

    [Fact]
    public void WithNothingToHoldTheVideoAgainst_TheNewFileFails()
    {
        // No video length in the new file and no frame count from its decode: nothing shows it holds all the video,
        // whatever the original says of itself.
        Assert.All(new[] { Source, Source with { VideoFrames = 172800 }, Source with { VideoSeconds = 7200 } }, original =>
            Assert.False(OptimizeVerifier.Check(original, Good, "hevc", 0).Single(c => c.Name == "Video length").Passed));

        // The frames alone do show it.
        Assert.True(OptimizeVerifier.Check(Source with { VideoFrames = 172800 }, Good, "hevc", 0, 172800).Single(c => c.Name == "Video length").Passed);
    }

    [Fact]
    public void AudioThatRunsWellPastThePicture_IsNoFailure_WhenTheFramesMatch()
    {
        // The original's video stops half a minute before its audio and doesn't say so; counted, the frames agree.
        var original = Source with { VideoFrames = 172080 };
        var copy = Good with { VideoSeconds = 7170 };

        Assert.True(OptimizeVerifier.Check(original, copy, "hevc", 0, 172080).Single(c => c.Name == "Video length").Passed);
        Assert.False(OptimizeVerifier.Check(Source, copy, "hevc", 0).Single(c => c.Name == "Video length").Passed);
    }

    [Fact]
    public void FramesThatNearlyMatch_DoNotExcuseVideoThatStopsMinutesEarly()
    {
        // A few frames at the end can stand for minutes (a still held to the credits): within the frames allowed to
        // go missing, and five minutes of picture gone.
        var original = Source with { VideoFrames = 172800 };
        var cut = Good with { VideoSeconds = 6900 };

        Assert.False(OptimizeVerifier.Check(original, cut, "hevc", 0, 172760).Single(c => c.Name == "Video length").Passed);
        Assert.False(OptimizeVerifier.Check(original, cut, "hevc", 0, 172800).Single(c => c.Name == "Video length").Passed);
        Assert.True(OptimizeVerifier.Check(original, Good with { VideoSeconds = 7060 }, "hevc", 0, 172800).Single(c => c.Name == "Video length").Passed);
    }

    [Theory]
    [InlineData("\"field_order\":\"tt\"", "interlaced")]
    [InlineData("\"color_transfer\":\"smpte2084\"", "HDR")]
    public async Task AFileThatIsHdrOrInterlacedAfterAll_IsNotEncoded_WhateverJellyfinsRecordSays(string field, string reason)
    {
        // Jellyfin's record (which chose it) says ordinary progressive video; the file itself says otherwise.
        var film = _h.Film();
        _h.Tools.SourceJson = WithVideo(FakeTools.Json("h264"), field);

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains(reason, outcome.Record.Reason, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Encodes);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task TheOriginalsFramesAreCounted_WhereItsContainerKeepsNoCount_AndMissingOnesFailTheNewFile()
    {
        // Both files say their video runs the whole two minutes: frames gone from the middle don't show in that.
        var film = _h.Film();
        _h.Tools.SourcePackets = 2880;
        _h.Tools.DecodeFrames = 2700;

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains("2880 frames", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);

        // Counted once the encode had succeeded, from the original, naming its main video stream.
        var count = Assert.Single(_h.Tools.Calls, c => c.Contains("-count_packets"));
        Assert.Equal(film.Path, count[^1]);
        Assert.Equal("v:0", count[count.ToList().IndexOf("-select_streams") + 1]);
    }

    [Fact]
    public async Task AllTheOriginalsFramesThere_PassesTheNewFile_AndWithNoCountItFails_WhateverLengthItGives()
    {
        // Neither file says how long its video runs: only the frames can show the new one whole.
        var film = _h.Film();
        _h.Tools.SourceJson = WithoutVideoLength(FakeTools.Json("h264"));
        _h.Tools.OutputJson = WithoutVideoLength(FakeTools.Json("hevc", marked: true));
        _h.Tools.SourcePackets = 2880;
        _h.Tools.DecodeFrames = 2880;
        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);
        Assert.Single(_h.Tools.Calls, c => c.Contains("-count_packets"));

        // Both files say their video runs the whole two minutes, and the count gives nothing: frames gone from the
        // middle wouldn't show in the lengths, so the lengths alone don't pass it.
        var other = _h.Film("Ronin (1998)");
        _h.Tools.SourceJson = FakeTools.Json("h264");
        _h.Tools.OutputJson = FakeTools.Json("hevc", marked: true);
        _h.Tools.SourcePackets = null;
        var decodes = _h.Tools.Calls.Count(c => c.Contains("-max_interleave_delta"));

        var outcome = await Run(other);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("couldn't be counted", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.Equal(2, _h.Tools.Calls.Count(c => c.Contains("-count_packets")));
        Assert.Equal(decodes, _h.Tools.Calls.Count(c => c.Contains("-max_interleave_delta")));
        Assert.Equal((byte)'O', TempLibrary.First(other.Path!));
        Assert.Equal(1000, new FileInfo(other.Path!).Length);
    }

    [Fact]
    public async Task ACountThatGaveNothingForTheGraphicsCardsFile_IsNotWaitedOnAgainThroughASecondEncode()
    {
        // It ran and gave nothing: it would give nothing for the processor's file either, hours later.
        var film = _h.Film();
        _h.Tools.SourcePackets = null;

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc"], _h.Tools.Encodes);
        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task TheOriginalsFramesAreStillCounted_WhenTheFirstEncodersResultCouldNotBeRead()
    {
        // The graphics card's file can't be read; the processor's can, and is short of frames.
        var film = _h.Film();
        _h.Tools.SourceJson = WithoutVideoLength(FakeTools.Json("h264"));
        _h.Tools.SourcePackets = 2880;
        _h.Tools.DecodeFrames = 2700;
        _h.Tools.DuringEncode = () => _h.Tools.OutputJson = _h.Tools.Encodes[^1] == "hevc_nvenc" ? null : FakeTools.Json("hevc", marked: true);

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains("2880 frames", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.Single(_h.Tools.Calls, c => c.Contains("-count_packets"));
        AssertOriginalInPlace(film);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ACountThatNeverRan_IsTriedAgainAnotherNight_WhereOneThatRanAndGaveNothingIsNot(bool neverStarts, bool again)
    {
        // Both files say how long their video runs, and it's the same: without the count that still isn't enough.
        var film = _h.Film();
        _h.Tools.CountNeverStarts = neverStarts;
        _h.Tools.SourcePackets = null;
        _h.Tools.DecodeFrames = 2880;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, again), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("couldn't be counted", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task ACountThatNeverRanForTheFirstEncoder_IsMadeForTheSecond()
    {
        // Neither file says how long its video runs, so the graphics card's result fails for want of a count; by the
        // time the processor's is checked, ffprobe starts again.
        var film = _h.Film();
        _h.Tools.SourceJson = WithoutVideoLength(FakeTools.Json("h264"));
        _h.Tools.OutputJson = WithoutVideoLength(FakeTools.Json("hevc", marked: true));
        _h.Tools.SourcePackets = 2880;
        _h.Tools.DecodeFrames = 2880;
        _h.Tools.DuringEncode = () => _h.Tools.CountNeverStarts = _h.Tools.Encodes[^1] == "hevc_nvenc";

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal((OptimizeState.Done, "libx265"), (outcome.Record!.State, outcome.Record.Encoder));
        Assert.Equal(2, _h.Tools.Calls.Count(c => c.Contains("-count_packets")));
    }

    [Fact]
    public async Task ACountThatMetErrors_IsNotTakenForTheOriginalsFrames()
    {
        // It may have stopped short of the end: a new file with as few frames would then pass as whole.
        var film = _h.Film();
        _h.Tools.SourceJson = WithoutVideoLength(FakeTools.Json("h264"));
        _h.Tools.OutputJson = WithoutVideoLength(FakeTools.Json("hevc", marked: true));
        _h.Tools.SourcePackets = 2000;
        _h.Tools.DecodeFrames = 2000;
        _h.Tools.CountMeetsErrors = true;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);

        // The same count, met with no errors, is believed.
        var other = _h.Film("Ronin (1998)");
        _h.Tools.CountMeetsErrors = false;
        Assert.Equal(OptimizeState.Done, (await Run(other)).Record!.State);
    }

    [Fact]
    public async Task ACountThatMetErrors_IsNotGoneBy_ThoughBothVideosRunAsLong()
    {
        // The count stopped at 2,000 of the original's frames, and the new file has as many, spread over the whole
        // running time: the lengths agree and the frames seem to, with a third of the video gone from the middle.
        var film = _h.Film();
        _h.Tools.SourcePackets = 2000;
        _h.Tools.DecodeFrames = 2000;
        _h.Tools.CountMeetsErrors = true;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("couldn't be counted", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEncoderThatNeverGotGoing_HasTheFileTriedAgain(bool hangs)
    {
        // FFmpeg that didn't start, or hung, says nothing about the file: it isn't set aside for good, as one an
        // encoder turned down is.
        var film = _h.Film();
        _h.Tools.EncoderStarts = _ => hangs;
        _h.Tools.EncoderHangs = _ => hangs;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AnEncoderTheSystemKilled_HasTheFileTriedAgain_AndSaysSo_NotWhatFfmpegLastPrinted()
    {
        // Out of memory, as a rule: nothing to do with the file, and FFmpeg had no chance to say what went wrong.
        // Windows has no such exit code to go by.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var film = _h.Film();
        _h.Tools.EncodeExit = ToolResult.KilledExit;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("short of memory", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Error while decoding", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Theory]
    [InlineData(255, "Input #0, matroska, from 'in.mkv':\nExiting normally, received signal 15.", true)]
    [InlineData(183, "Error opening input files: Invalid data found when processing input\nExiting normally, received signal 15.", true)]
    [InlineData(255, "", true)]
    [InlineData(183, "Error opening input files: Invalid data found when processing input", false)]
    [InlineData(255, "Input #0, matroska, from 'in.mkv':\nError while decoding stream #0:0", false)]
    [InlineData(255, "Exiting normally, received signal 15.mkv: Invalid data found when processing input", false)]
    [InlineData(255, "    title : Exiting normally, received signal 15.\nError while decoding stream #0:0", false)]
    public async Task AnEncodeCutOffByARestart_HasTheFileTriedAgain_UnlessFfmpegSaysWhatWasWrong(int exit, string printed, bool again)
    {
        // Restarting the service asks FFmpeg to stop too, and it can be gone before Jellyfin cancels the run. The same
        // numbers with only an error are FFmpeg turning the file down.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var film = _h.Film();
        _h.Tools.EncodeExit = exit;
        _h.Tools.EncodeErrors = printed;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, again), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains(again ? "restarting" : "FFmpeg couldn't encode", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("output probe")]
    [InlineData("count")]
    [InlineData("decode")]
    public async Task AToolTheSystemKilled_AroundTheEncode_HasTheFileTriedAgain_AndIsNotPutDownToTheFile(string tool)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var film = _h.Film();
        _h.Tools.Killed = tool;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("short of memory", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("couldn't read", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("couldn't be counted", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("didn't pass its checks", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task EachEncoder_StartsTheFilesBarFromNothing()
    {
        // The card hangs without getting anywhere, and the processor takes over: its start is told, so the time the
        // card sat there isn't taken for the pace of the one doing the work.
        var film = _h.Film();
        _h.Tools.EncoderHangs = encoder => encoder == "hevc_nvenc";
        var bar = new List<double>();

        var outcome = await _h.Runner.RunAsync(film, TempLibrary.InLibrary, Card, bar.Add, CancellationToken.None);

        Assert.Equal(OptimizeState.Done, outcome.Record!.State);
        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal([0, 0], bar.Take(2));
        Assert.True(bar[2] > 0);
    }

    [Fact]
    public async Task AFinishedEncode_FillsItsShareOfTheBar_WhereverFfmpegsLastReportLeftIt()
    {
        // FFmpeg's last report is short of the file's length, as it is in life: the bar isn't left just under the
        // encode's share while the new file is read and the original's frames counted.
        var film = _h.Film();
        _h.Tools.SourceJson = FakeTools.Json("h264", seconds: 121);
        _h.Tools.OutputJson = FakeTools.Json("hevc", seconds: 121, marked: true);
        var bar = new List<double>();

        var outcome = await _h.Runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, bar.Add, CancellationToken.None);

        Assert.Equal(OptimizeState.Done, outcome.Record!.State);
        var encoded = bar.IndexOf(OptimizeActivity.EncodeShare);
        Assert.True(encoded > 0);
        Assert.InRange(bar[encoded - 1], 80, OptimizeActivity.EncodeShare - 0.1);
        Assert.All(bar.Skip(encoded + 1), at => Assert.True(at > OptimizeActivity.EncodeShare));
    }

    [Fact]
    public async Task AnEncoderThatTurnedTheFileDown_WithANegativeExitCode_IsNotTakenForOneThatNeverGotGoing()
    {
        // As FFmpeg's exit codes are on Windows: it ran, and this is its answer about the file.
        var film = _h.Film();
        _h.Tools.EncodeExit = -22;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AGraphicsCardThatNeverGotGoing_HasTheFileTriedAgain_ThoughTheProcessorTurnedItDown()
    {
        var film = _h.Film();
        _h.Tools.EncoderStarts = encoder => encoder != "hevc_nvenc";
        _h.Tools.EncoderWorks = encoder => encoder != "libx265";

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task ANewFileWhoseVideoStopsEarly_IsDiscarded()
    {
        var film = _h.Film();
        _h.Tools.OutputJson = WithVideo(FakeTools.Json("hevc", marked: true), "\"duration\":\"60.0\"");

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains("video runs", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Theory]
    [InlineData(2880, OptimizeState.Done)]
    [InlineData(2000, OptimizeState.Failed)]
    public async Task ANewFileIsUsedOnlyWithAllTheOriginalsFrames(int decoded, OptimizeState expected)
    {
        var film = _h.Film();
        _h.Tools.SourceJson = WithVideo(FakeTools.Json("h264"), "\"nb_frames\":\"2880\"");
        _h.Tools.DecodeFrames = decoded;

        var outcome = await Run(film);

        Assert.Equal(expected, outcome.Record!.State);
        Assert.Equal(expected == OptimizeState.Done ? (byte)'N' : (byte)'O', TempLibrary.First(film.Path!));
    }

    // What the encode itself can say.
    [Fact]
    public async Task WhenTheGraphicsCardsResultFailsItsChecks_TheProcessorIsTried()
    {
        var film = _h.Film();
        _h.Tools.DuringEncode = () => _h.Tools.OutputJson = FakeTools.Json("hevc", seconds: _h.Tools.Encodes[^1] == "hevc_nvenc" ? 60 : 120, marked: true);

        var outcome = await Run(film, choice: Card);

        Assert.Equal((OptimizeState.Done, "libx265"), (outcome.Record!.State, outcome.Record.Encoder));
        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task WhenBothEncodersResultsFailTheirChecks_TheOriginalStays()
    {
        var film = _h.Film();
        _h.Tools.OutputJson = FakeTools.Json("hevc", seconds: 60, marked: true);

        var outcome = await Run(film, choice: Card);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Equal(2, _h.Tools.Encodes.Count);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AnOriginalWithVideoThatCannotBeRead_IsLeftAlone_AndNoOtherEncoderIsTried()
    {
        var film = _h.Film();
        _h.Tools.EncodeExit = OptimizeCommand.DamagedSourceExit;

        var outcome = await Run(film, choice: Card);

        // The new file looks whole and is smaller: only FFmpeg's exit says frames are missing from it.
        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains("can't be read", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.Equal(["hevc_nvenc"], _h.Tools.Encodes);
        Assert.Contains("-max_error_rate", _h.Tools.Calls.Single(c => c.Contains("-c:v:0")));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task WhenFfprobeDoesNotStart_TheFileIsTriedAgainAnotherNight()
    {
        var film = _h.Film();
        _h.Tools.ProbeNeverStarts = true;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Equal(OptimizeSkip.None, _h.Journal.History("hevc", OptimizeSettings.Standard)(film));
        Assert.Empty(_h.Tools.Encodes);
    }

    // What's found before hours are spent encoding.
    [Fact]
    public async Task PictureSubtitlesAnMp4CannotKeep_StopTheFileBeforeItIsEncoded()
    {
        var film = _h.Film(extension: ".mp4");
        _h.Tools.SourceJson = FakeTools.Json("h264", subtitle: "hdmv_pgs_subtitle");

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains("hdmv_pgs_subtitle", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Encodes);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task TextSubtitlesInAnMp4_AreConvertedToItsOwnKind()
    {
        var film = _h.Film(extension: ".mp4");

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Done, outcome.Record!.State);
        Assert.Contains("mov_text", _h.Tools.Calls.Single(c => c.Contains("-c:v:0")));
    }

    [Fact]
    public async Task AnEarlierOriginalStillKept_IsFoundBeforeTheEncode()
    {
        var film = _h.Film();
        var earlier = _h.Library.Plan(film.Path!, null).Original!;
        TempLibrary.Write(earlier, 5000, (byte)'E');

        var outcome = await Run(film);

        Assert.Null(outcome.Record);
        Assert.Contains(earlier, outcome.PassedOver, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Encodes);
        Assert.Empty(_h.Journal.Saves);
        Assert.Equal((byte)'E', TempLibrary.First(earlier));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task AFileAlreadyWhereTheCopyWouldGo_IsFoundBeforeTheEncode()
    {
        var film = _h.Film();
        var there = _h.Library.Plan(film.Path!, null, _h.Library.InFolder).Final;
        TempLibrary.Write(there, 77, (byte)'X');

        var outcome = await Run(film, _h.Library.InFolder);

        Assert.Null(outcome.Record);
        Assert.Contains("already a file", outcome.PassedOver, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Encodes);
        Assert.Equal((byte)'X', TempLibrary.First(there));
    }

    [Fact]
    public async Task AStopThatComesAfterTheChecks_StillComesBeforeAnyFileMoves()
    {
        var film = _h.Film();
        using var cancel = new CancellationTokenSource();
        _h.Tools.DuringDecode = cancel.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(film, token: cancel.Token));

        var note = Assert.Single(_h.Journal.Saves);
        Assert.Equal((OptimizeState.Failed, true), (note.State, note.Retry));
        AssertOriginalInPlace(film);
    }

    // Interrupted swaps.
    [Fact]
    public async Task AnInterruptedSwap_IsPutRight_AndTheFileOptimizedInTheSameRun()
    {
        var film = _h.Film();
        Interrupt(film);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var records = _h.Journal.All();
        Assert.Equal([OptimizeState.Failed, OptimizeState.Done], records.Select(r => r.State));
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(records[1].Original!));
        Assert.Equal(1000, new FileInfo(records[1].Original!).Length);
    }

    [Fact]
    public async Task TurnedOff_ARunStillPutsRightAnInterruptedSwap_AndOptimizesNothing()
    {
        var film = _h.Film();
        Interrupt(film);
        _h.Config = new PluginConfiguration();
        var tasks = Substitute.For<ITaskManager>();

        // Shown on the page, and Start is allowed for just this.
        var before = _h.Service.Status();
        Assert.Equal(1, before.Totals.Interrupted);
        Assert.Contains("interrupted", before.Message, StringComparison.Ordinal);
        Assert.Equal("Swapping", Assert.Single(before.Recent).State);
        Assert.NotNull(Controller(tasks).Start().Value);
        tasks.Received(1).QueueIfNotRunning<OptimizeTask>();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Calls);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(1000, new FileInfo(film.Path!).Length);
        Assert.Equal(OptimizeState.Failed, _h.Journal.All().Single().State);
        Assert.Equal(0, _h.Service.Status().Totals.Interrupted);
        Assert.IsType<BadRequestObjectResult>(Controller(tasks).Start().Result);
    }

    [Fact]
    public async Task ASwapThatCannotBePutRightYet_StaysOpen_AndDoesNotHoldUpTheOtherFiles()
    {
        // Its drive is offline: neither the library's file nor the original aside can be seen.
        var away = _h.Library.Film(1000, "Ronin (1998)");
        var plan = _h.Library.Plan(away, 400, id: "0123456789abcdef0123456789abcdef");
        File.Delete(away);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping) with { Id = "open" });
        var film = _h.Film();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        var open = _h.Journal.Find("open")!;
        Assert.Equal(OptimizeState.Swapping, open.State);
        Assert.NotNull(open.Reason);

        // Its work file is what recovery would use: the clear-out of leftovers leaves it.
        Assert.True(File.Exists(plan.Work));
        Assert.Equal(1, _h.Service.Status().Totals.Interrupted);
    }

    // Turned off.
    [Fact]
    public async Task TurnedOffMidEncode_TheFileInHandIsLeftAsItIs_AndTheRunEnds()
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(_h.Tools.Encodes);
        AssertOriginalInPlace(first, 2000);
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.Contains("turned off", _h.Service.Status().Message, StringComparison.Ordinal);

        // The encode was ended there and then: the new file was never checked, let alone finished.
        Assert.DoesNotContain(_h.Tools.Calls, call => call.Contains("-max_interleave_delta"));

        // On record as cut short, so it's taken up again once the optimizer is back on.
        var noted = _h.Journal.All().Single();
        Assert.Equal((OptimizeState.Failed, true), (noted.State, noted.Retry));
        Assert.Contains("turned off", noted.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenOtherLibrariesMidEncode_TheFileInHandIsLeftAsItWas_AndTheRunEnds()
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = [OptimizeTestData.Shows.ToString("N")] };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // The run chose its files by the libraries it began with; the page no longer names the one they're in.
        Assert.Single(_h.Tools.Encodes);
        AssertOriginalInPlace(first, 2000);
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.Contains("settings were changed", _h.Service.Status().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFolderThatLeavesTheChosenLibrariesMidEncode_HasItsFileLeftAsItWas_AndTheRunGoesOn()
    {
        // Nothing is saved, so the run doesn't end: Jellyfin's folders changed, not the optimizer's settings.
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        _h.Tools.DuringEncode = () => _h.Host.LibrariesOf[_h.Library.Root] = [OptimizeTestData.Shows];

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // The first was encoded and not swapped in; the second, in the same folder, was reached and never started.
        Assert.Single(_h.Tools.Encodes);
        AssertOriginalInPlace(first, 2000);
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_h.Library.Root, ".lumen", "work")));
        Assert.Empty(_h.Journal.All());
        Assert.Equal("0 files optimized, 2 left for next time.", _h.Service.Status().Message);
    }

    [Fact]
    public async Task TheSameLibrariesSavedAgainMidEncode_WrittenAnotherWay_DoNotEndTheRun()
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        var movies = OptimizeTestData.Movies;
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = [movies.ToString("D").ToUpperInvariant(), movies.ToString("N"), "junk"] };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(2, _h.Tools.Encodes.Count);
        Assert.Equal((byte)'N', TempLibrary.First(first.Path!));
        Assert.Equal((byte)'N', TempLibrary.First(second.Path!));
    }

    // Set another way, mid-run.
    [Fact]
    public async Task SentToAnotherFolderMidEncode_TheFileInHandIsNotPutInTheLibrary_AndTheRunEnds()
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        var folder = Path.Combine(_h.Library.Base, "Optimized");
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeLocation = OptimizeSettings.InFolder, OptimizeFolder = folder };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // The run began replacing files in the library; the page now says the library isn't touched.
        Assert.Single(_h.Tools.Encodes);
        AssertOriginalInPlace(first, 2000);
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.False(Directory.Exists(folder));
        Assert.Contains("settings were changed", _h.Service.Status().Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_h.Tools.Calls, call => call.Contains("-max_interleave_delta"));
        var noted = _h.Journal.All().Single();
        Assert.Equal((OptimizeState.Failed, true), (noted.State, noted.Retry));

        // The next run goes by the new settings: both files are optimized into the folder, the library left alone.
        _h.Tools.DuringEncode = null;
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(3, _h.Tools.Encodes.Count);
        Assert.Equal((byte)'O', TempLibrary.First(first.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.Equal(2, _h.Journal.All().Count(r => r.Copy));
    }

    [Theory]
    [InlineData("codec")]
    [InlineData("encoder")]
    [InlineData("quality")]
    [InlineData("1080p rate")]
    [InlineData("4K rate")]
    [InlineData("folder")]
    public async Task AnotherFormat_Encoder_Quality_Rate_OrFolderMidRun_EndsTheRunBeforeTheNextFile(string changed)
    {
        _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        var began = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeLocation = OptimizeSettings.InFolder, OptimizeFolder = Path.Combine(_h.Library.Base, "One") };
        _h.Config = began;

        // Saved once the first file's checks are done: too late to stop that one's encode, in time for its swap.
        _h.Tools.DuringDecode = () => _h.Config = new PluginConfiguration
        {
            OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen,
            OptimizeCodec = changed == "codec" ? OptimizeSettings.H264 : began.OptimizeCodec,
            OptimizeQuality = changed == "quality" ? OptimizeSettings.Highest : began.OptimizeQuality,
            OptimizeHdMbps = changed == "1080p rate" ? 5 : began.OptimizeHdMbps,
            OptimizeUhdMbps = changed == "4K rate" ? 5 : began.OptimizeUhdMbps,
            OptimizeEncoder = changed == "encoder" ? OptimizeSettings.EncoderSoftware : began.OptimizeEncoder,
            OptimizeLocation = OptimizeSettings.InFolder,
            OptimizeFolder = changed == "folder" ? Path.Combine(_h.Library.Base, "Two") : began.OptimizeFolder,
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(_h.Tools.Encodes);
        Assert.DoesNotContain(_h.Journal.All(), r => r.State is OptimizeState.Done or OptimizeState.Swapping);
        Assert.False(Directory.Exists(Path.Combine(_h.Library.Base, "One", "Movies")));
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.Contains("settings were changed", _h.Service.Status().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherDaysForOriginalsMidRun_DoNotEndIt()
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(2, _h.Tools.Encodes.Count);
        Assert.Equal((byte)'N', TempLibrary.First(first.Path!));
        Assert.Equal((byte)'N', TempLibrary.First(second.Path!));
    }

    [Theory]
    [InlineData(0, null, true)]
    [InlineData(60, null, true)]
    [InlineData(30, OptimizeSettings.InFolder, true)]
    [InlineData(30, null, false)]
    public async Task OriginalsPastTheirDays_StopBeingDeleted_OnceTheDaysOrThePlaceAreChanged_OrTheOptimizerTurnedOff(int days, string? location, bool on)
    {
        _h.Film("Heat (1995)", 2000);
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var originals = _h.Journal.All().Select(r => r.Original!).ToList();
        _h.Time.Advance(TimeSpan.FromDays(40));

        // Saved while the first of the two is being deleted.
        var began = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        var saved = new PluginConfiguration
        {
            OptimizeEnabled = on,
            OptimizeLibraries = OptimizeTestData.Chosen,
            OptimizeOriginalsDays = days,
            OptimizeLocation = location ?? OptimizeSettings.InLibrary,
            OptimizeFolder = location is null ? null : Path.Combine(_h.Library.Base, "Optimized"),
        };
        _h.ConfigStore.Current.Returns(_ => originals.TrueForAll(File.Exists) ? began : saved);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(originals, File.Exists);
        Assert.Single(_h.Journal.All(), r => r.OriginalKept);
    }

    // A file that never gets through.
    [Fact]
    public async Task AFileWhoseCheckNeverRuns_WaitsAWeek_AfterThreeTriesInARow_AndIsNeverGivenUpOn()
    {
        var film = _h.Film();
        _h.Tools.CountNeverStarts = true;

        var first = (await Run(film)).Record!;
        var second = (await Run(film)).Record!;
        var third = (await Run(film)).Record!;

        // Still to be tried again, all three: the third only not at once.
        Assert.Equal((true, true, true), (first.Retry, second.Retry, third.Retry));
        Assert.Equal((null, null, third.At.AddDays(7)), (first.RetryAfter, second.RetryAfter, third.RetryAfter));
        Assert.DoesNotContain("waits a week", second.Reason, StringComparison.Ordinal);
        Assert.EndsWith(OptimizeRules.PacedNote, third.Reason, StringComparison.Ordinal);
        Assert.Equal(OptimizeSkip.TriedBefore, _h.Journal.History("hevc", OptimizeSettings.Standard, now: _h.Time.GetUtcNow())(film));
        Assert.Equal(OptimizeSkip.TriedBefore, _h.Journal.History("hevc", OptimizeSettings.Standard)(film));

        // No fourth night, nor any night that week.
        var encodes = _h.Tools.Encodes.Count;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        _h.Time.Advance(TimeSpan.FromDays(6));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal(encodes, _h.Tools.Encodes.Count);

        // The week over, it's tried by itself; and waits another when that try goes the same way.
        _h.Time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(OptimizeSkip.None, _h.Journal.History("hevc", OptimizeSettings.Standard, now: _h.Time.GetUtcNow())(film));
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(encodes + 1, _h.Tools.Encodes.Count);
        var fourth = _h.Journal.All()[^1];
        Assert.Equal((true, fourth.At.AddDays(7)), (fourth.Retry, fourth.RetryAfter));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AFileWaitingItsWeek_IsTriedAtTheNextRun_WhenTheAdminAsks()
    {
        var film = _h.Film();
        _h.Tools.CountNeverStarts = true;
        await Run(film);
        await Run(film);
        var waiting = (await Run(film)).Record!;

        // Offered on the page though it's "to be tried again": the wait is what the admin can end.
        var shown = _h.Service.Status().Recent.Single(r => r.Id == waiting.Id);
        Assert.Equal((true, true), (shown.Retry, shown.CanRetry));
        Assert.Equal(1, _h.Service.Status().Totals.Retryable);

        Assert.Equal((true, null), _h.Service.Retry(waiting.Id));

        var asked = _h.Journal.Find(waiting.Id)!;
        Assert.Equal((true, null), (asked.Retry, asked.RetryAfter));
        Assert.DoesNotContain("waits a week", asked.Reason, StringComparison.Ordinal);
        Assert.False(_h.Service.Status().Recent.Single(r => r.Id == waiting.Id).CanRetry);

        // ffprobe is put right meanwhile: the try the admin asked for gets through.
        _h.Tools.CountNeverStarts = false;
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(OptimizeState.Done, _h.Journal.All()[^1].State);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task ARunStoppedOnTheSameFileThreeTimesRunning_LeavesItAWeek()
    {
        var film = _h.Film();
        for (var night = 1; night <= 3; night++)
        {
            using var cancel = new CancellationTokenSource();
            _h.Tools.DuringEncode = cancel.Cancel;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Service.RunAsync(_progress, cancel.Token));

            var noted = _h.Journal.All()[^1];
            Assert.Equal((true, night == 3), (noted.Retry, noted.RetryAfter is not null));
        }

        Assert.Equal(3, _h.Journal.All().Count);
        _h.Tools.DuringEncode = null;
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(3, _h.Tools.Encodes.Count);
        AssertOriginalInPlace(film);

        _h.Time.Advance(TimeSpan.FromDays(7));
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task ASwapInterruptedOnTheSameFileThreeTimesRunning_IsPutRight_AndThenLeftAWeek()
    {
        var film = _h.Film();
        var plan = _h.Library.Plan(film.Path!, 400);
        var cutShort = OptimizeFilesTests.Record(plan, OptimizeState.Failed) with { Retry = true };
        _h.Journal.SaveAll([cutShort with { Id = "a" }, cutShort with { Id = "b" }, OptimizeFilesTests.Record(plan, OptimizeState.Swapping)]);
        _h.Config = new PluginConfiguration();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var settled = _h.Journal.Find("job1")!;
        Assert.Equal((OptimizeState.Failed, true, settled.At.AddDays(7)), (settled.State, settled.Retry, settled.RetryAfter));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Theory]
    [InlineData("RR", true)]
    [InlineData("R", false)]
    [InlineData("", false)]
    [InlineData("RFR", false)]
    [InlineData("RNR", false)]
    [InlineData("RRF", false)]
    [InlineData("RRo", true)]
    [InlineData("RRs", false)]
    [InlineData("RRc", false)]
    [InlineData("RoR", true)]
    [InlineData("FRR", true)]
    [InlineData("RRRRR", true)]
    public void OnlyTriesAtTheSameFile_ForTheSameFormat_OneAfterTheOther_CountTowardTheThree(string before, bool waits)
    {
        // R: cut short, to be tried again. F: failed for good. N: saved nothing. o: R for another file.
        // s: R for a file of another size at this path. c: R for another format.
        var film = _h.Film();
        var plan = _h.Library.Plan(film.Path!, null);
        var again = OptimizeFilesTests.Record(plan, OptimizeState.Failed) with { Retry = true };
        OptimizeRecord Earlier(char kind) => kind switch
        {
            'F' => again with { Retry = false },
            'N' => again with { State = OptimizeState.NoSaving, Retry = false },
            'o' => again with { Source = plan.Source + ".other" },
            's' => again with { SourceSize = 999 },
            'c' => again with { ToCodec = "h264" },
            _ => again,
        };

        var history = before.Select((kind, i) => Earlier(kind) with { Id = $"earlier{i}" }).ToList();

        var written = OptimizeRules.Paced(again with { Reason = "The run stopped before this file was finished." }, history);

        // Never the end of trying: only ever a wait.
        Assert.True(written.Retry);
        Assert.Equal(waits ? again.At.AddDays(OptimizeRules.RetryWaitDays) : null, written.RetryAfter);
        Assert.Equal(waits, written.Reason!.EndsWith(OptimizeRules.PacedNote, StringComparison.Ordinal));

        // Written a second time (a record put right after an interruption keeps its id), it says so once.
        var twice = OptimizeRules.Paced(written, history);
        Assert.Equal(written.Reason, twice.Reason);

        // Only a try that asks to be made again is ever changed.
        var forGood = again with { Retry = false };
        Assert.Same(forGood, OptimizeRules.Paced(forGood, history));
        var done = again with { State = OptimizeState.Done };
        Assert.Same(done, OptimizeRules.Paced(done, history));
    }

    [Fact]
    public async Task ACountThatNeverRanForTheGraphicsCardsFile_IsStillTriedAgain_WhenTheProcessorThenCannotEncode()
    {
        // The card's file was fine as far as anyone could tell; what stopped it says nothing about the file. The
        // processor's failure, which comes last, isn't what decides whether there's another night for it.
        var film = _h.Film();
        _h.Tools.CountNeverStarts = true;
        _h.Tools.EncoderWorks = encoder => encoder != "libx265";

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task ACountThatNeverRanForTheGraphicsCardsFile_IsStillTriedAgain_WhenTheProcessorsFileComesOutNoSmaller()
    {
        // The card got it smaller; the processor's size says nothing about that file.
        var film = _h.Film();
        _h.Tools.CountNeverStarts = true;
        _h.Tools.WorkSize = _ => _h.Tools.Encodes.Count > 1 ? 1400 : 400;

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("couldn't be counted", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task ACountThatNeverRanForTheGraphicsCardsFile_IsStillTriedAgain_WhenTheProcessorsFileIsNoSmallerOnceWhole()
    {
        // The count runs for the processor's file, which passes its checks and is found too big only at the end.
        var film = _h.Film();
        _h.Tools.CountNeverStarts = true;
        _h.Tools.WorkSize = _ =>
        {
            _h.Tools.CountNeverStarts = _h.Tools.Encodes.Count == 1;
            return _h.Tools.Encodes.Count == 1 ? 400 : 900;
        };
        _h.Tools.DuringDecode = () => TempLibrary.Write(_h.Tools.Calls.Last(c => c.Contains("-c:v:0"))[^1], 1400, (byte)'N');

        var outcome = await Run(film, choice: Card);

        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Equal(outcome.Record, Assert.Single(_h.Journal.All()));

        // In one write: "no saving" is never on record, where Jellyfin stopping would leave it for good.
        Assert.DoesNotContain(_h.Journal.Saves, r => r.State == OptimizeState.NoSaving);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task ADecodeThatNeverGotGoing_IsWhatTheFailureSays_NotThatFramesCouldNotBeCounted()
    {
        var film = _h.Film();
        _h.Tools.DecodeFrames = null;
        _h.Tools.DecodeCompletes = false;

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains("couldn't be decoded to the end", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AFileInterruptedWhileReplacingItsOwn_WhoseFolderIsGone_HoldsUpOthersOnlyUntilTheFolderIsMadeAgain()
    {
        // Its original and Lumen's folder may have been removed for good, or be on a drive that's offline: from here
        // the two look the same.
        var heat = _h.Film("Heat (1995)");
        var plan = _h.Library.Plan(heat.Path!, null);
        File.Delete(heat.Path!);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping));
        _h.Scanner.Files.Clear();
        var ronin = _h.Film("Ronin (1998)");
        var work = Path.GetDirectoryName(plan.Work)!;

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Encodes);
        Assert.False(Directory.Exists(plan.Hidden));
        Assert.Contains($"folder at {work} can't be seen", _h.Service.Status().Message, StringComparison.Ordinal);

        // As the message says to.
        Directory.CreateDirectory(work);
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(OptimizeState.Swapping, _h.Journal.Find("job1")!.State);
        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'N', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task AnInterruptedFilesUnseenWorkFolder_HoldsUpNoFileThatWorksInAnotherFolder()
    {
        // Files now replace their own in the library: their work folder is the library's, not the one waited on.
        var heat = _h.Film("Heat (1995)");
        var plan = _h.Library.Plan(heat.Path!, 400, _h.Library.InFolder);
        File.Delete(heat.Path!);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping));
        Directory.Move(plan.Hidden, Path.Combine(_h.Library.Base, "offline"));
        var ronin = _h.Film("Ronin (1998)");

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(OptimizeState.Swapping, _h.Journal.Find("job1")!.State);
        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'N', TempLibrary.First(ronin.Path!));
        Assert.False(Directory.Exists(plan.Hidden));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoWorkFolderIsMade_WhereAnInterruptedFilesOneCannotBeSeen(bool throughALink)
    {
        // The drive optimized files go to is offline, an empty folder in its place, and an interrupted file's work
        // file is on it; that file's own library file is gone. Another film comes up in the same run. The folder may
        // since have been set by another name for the same place.
        var folder = Path.Combine(_h.Library.Base, "Optimized");
        Directory.CreateDirectory(folder);
        var set = throughALink ? Directory.CreateSymbolicLink(Path.Combine(_h.Library.Base, "Linked"), folder).FullName : folder;
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeLocation = OptimizeSettings.InFolder, OptimizeFolder = set };
        var heat = _h.Film("Heat (1995)");
        var plan = _h.Library.Plan(heat.Path!, 400, _h.Library.InFolder);
        File.Delete(heat.Path!);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping));
        var ronin = _h.Film("Ronin (1998)");
        var away = Path.Combine(_h.Library.Base, "offline");
        Directory.Move(plan.Hidden, away);

        await _h.Service.RunAsync(_progress, CancellationToken.None);
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // Made again on the stand-in, the folder would read as the work file being gone: the job closed, and the file
        // cleared as a leftover once the drive is back.
        Assert.Empty(_h.Tools.Encodes);
        Assert.False(Directory.Exists(plan.Hidden));
        Assert.Equal(OptimizeState.Swapping, _h.Journal.Find("job1")!.State);
        Assert.Equal((byte)'O', TempLibrary.First(ronin.Path!));

        Directory.Move(away, plan.Hidden);
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));
        Assert.Equal(OptimizeState.Swapping, _h.Journal.Find("job1")!.State);
        Assert.Single(_h.Tools.Encodes);
    }

    [Theory]
    [InlineData("swap")]
    [InlineData("swap, original gone")]
    [InlineData("swap, original unreadable")]
    [InlineData("undo")]
    public async Task NoWorkFolderIsMade_WhereAFileInterruptedInTheLibraryMayNeedIt(string interrupted)
    {
        if (interrupted.EndsWith("unreadable", StringComparison.Ordinal) && (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess))
        {
            return;
        }

        var heat = _h.Film("Heat (1995)");
        var plan = _h.Library.Plan(heat.Path!, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        if (interrupted == "undo")
        {
            // The original is in the library, and there's a second one aside that can't be read.
            File.Copy(heat.Path!, plan.Original!);
        }
        else
        {
            File.Move(heat.Path!, plan.Original!);
            File.Copy(plan.Work, plan.Final);
        }

        _h.Journal.Save(OptimizeFilesTests.Record(plan, interrupted == "undo" ? OptimizeState.Done : OptimizeState.Swapping) with { Undoing = interrupted == "undo" });
        var work = Path.GetDirectoryName(plan.Work)!;
        if (interrupted.EndsWith("gone", StringComparison.Ordinal))
        {
            File.Delete(plan.Original!);
        }
        else if (interrupted.EndsWith("unreadable", StringComparison.Ordinal) && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(plan.Original!, UnixFileMode.None);
        }

        // An Undo's second copy goes out of sight with the rest of Lumen's folder.
        Directory.Move(interrupted == "undo" ? plan.Hidden : work, Path.Combine(_h.Library.Base, "offline"));
        _h.Scanner.Files.Clear();
        var ronin = _h.Film("Ronin (1998)");
        var thief = _h.Film("Thief (1981)");

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var left = _h.Journal.Find("job1")!;
        Assert.True(left.State == OptimizeState.Swapping || left.Undoing);
        Assert.False(Directory.Exists(work));
        Assert.Contains($"folder at {work} can't be seen", _h.Service.Status().Message, StringComparison.Ordinal);

        // One is read to find that out, not every file in the library, every night.
        Assert.Single(new[] { ronin, thief }, f => _h.Tools.Calls.Any(c => c.Contains(f.Path!)));
        Assert.Equal((byte)'O', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task ANewFileWhoseFramesTheCheckDoesNotCount_IsNotTakenOnItsLengthAlone()
    {
        // The original's frames are known; the decode ran through and gave no count to hold against them.
        var film = _h.Film();
        _h.Tools.DecodeFrames = null;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("couldn't be counted against the original's", outcome.Record.Reason, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AFileBothEncodersFailOnForGood_IsNotTriedAgain()
    {
        var film = _h.Film();
        _h.Tools.EncoderWorks = _ => false;

        var outcome = await Run(film, choice: Card);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
    }

    // Settings put back, or only spelled another way.
    [Fact]
    public async Task SettingsChangedAndPutBackWhileAFileWasInHand_StillEndTheRun()
    {
        _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        var began = _h.Config;
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeCodec = OptimizeSettings.H264 };

        // Put back as the file in hand is noted as left: before the run looks again, between two files.
        _h.Journal.Fails = _ =>
        {
            _h.Config = began;
            return false;
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.Contains("settings were changed", _h.Service.Status().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSameSettingsSavedAgain_DoNotEndTheRun(bool toAFolder)
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        var folder = Path.Combine(_h.Library.Base, "Optimized");
        PluginConfiguration Saved(string? spelled) => new()
        {
            OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen,
            OptimizeLocation = toAFolder ? OptimizeSettings.InFolder : OptimizeSettings.InLibrary,
            OptimizeFolder = spelled,
        };
        _h.Config = Saved(toAFolder ? folder : null);

        // The same folder with a slash after it; or, with files going in the library, a folder that isn't used.
        _h.Tools.DuringEncode = () => _h.Config = Saved(toAFolder ? folder + Path.DirectorySeparatorChar : folder);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(2, _h.Tools.Encodes.Count);
        Assert.Equal(2, _h.Journal.All().Count(r => r.State == OptimizeState.Done));
        Assert.Equal(toAFolder ? (byte)'O' : (byte)'N', TempLibrary.First(first.Path!));
        Assert.Equal(toAFolder ? (byte)'O' : (byte)'N', TempLibrary.First(second.Path!));
    }

    [Fact]
    public async Task TurnedOffWhileTheGraphicsCardsEncodeFails_TheProcessorIsNotStarted()
    {
        var film = _h.Film();
        var on = true;
        _h.Tools.EncoderWorks = encoder =>
        {
            on = false;
            return encoder != "hevc_nvenc";
        };

        var outcome = await _h.Runner.RunAsync(film, TempLibrary.InLibrary, Card, _ => { }, () => on, CancellationToken.None);

        Assert.Equal(["hevc_nvenc"], _h.Tools.Encodes);
        Assert.Null(outcome.Record);
        Assert.Contains("turned off", outcome.PassedOver, StringComparison.Ordinal);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task TurnedOffWhileTheNewFileIsChecked_NothingIsSwapped()
    {
        var film = _h.Film();
        var on = true;
        _h.Tools.DuringDecode = () => on = false;

        var outcome = await _h.Runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, _ => { }, () => on, CancellationToken.None);

        Assert.Null(outcome.Record);
        AssertOriginalInPlace(film);
        var noted = _h.Journal.All().Single();
        Assert.Equal((OptimizeState.Failed, true), (noted.State, noted.Retry));
    }

    [Fact]
    public async Task AFileLeftWhenTheOptimizerWasTurnedOff_IsOptimizedOnceItIsBackOn()
    {
        var film = _h.Film();
        _h.Tools.DuringEncode = () => _h.Config = new PluginConfiguration();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        _h.Tools.DuringEncode = null;
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Done, _h.Journal.All()[^1].State);
    }

    // Checks that couldn't be run.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task ACheckThatCouldNotBeRun_IsTriedAgainAnotherNight_WhereOneThatFailedIsNot(bool probeNeverStarts, bool decodeStalls, bool again)
    {
        var film = _h.Film();
        _h.Tools.OutputProbeNeverStarts = probeNeverStarts;
        _h.Tools.DecodeStalls = decodeStalls;
        _h.Tools.DecodeErrors = again ? 0 : 3;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, again), (outcome.Record!.State, outcome.Record.Retry));
        AssertOriginalInPlace(film);
    }

    // Links.
    [Fact]
    public async Task ALumenFolderThatIsALinkToAnotherFolder_IsNeverWorkedIn()
    {
        var film = _h.Film();
        var elsewhere = Path.Combine(_h.Library.Base, "elsewhere");
        var theirs = Path.Combine(elsewhere, "work", "0123456789abcdef0123456789abcdef.mkv");
        TempLibrary.Write(theirs, 50);
        Directory.CreateSymbolicLink(Path.Combine(_h.Library.Root, ".lumen"), elsewhere);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.True(File.Exists(theirs));
        Assert.Equal(["0123456789abcdef0123456789abcdef.mkv"], Directory.EnumerateFiles(elsewhere, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.Empty(_h.Journal.All());
    }

    // A swap whose moves failed.
    [Fact]
    public async Task ASwapWhoseMovesFailedPartWay_EndsTheRun_AndIsPutRightAtTheNext()
    {
        var first = _h.Film("Heat (1995)", 2000);
        var second = _h.Film("Ronin (1998)");
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            // The original moves aside; then the share drops.
            if (++moves > 1)
            {
                throw new IOException("The network path was not found.");
            }

            File.Move(from, to);
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);
        OptimizeFiles.MoveForTests.Value = null;

        // Nothing else is touched once a move has failed like that.
        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(second.Path!));
        Assert.False(File.Exists(first.Path));
        var open = _h.Journal.All().Single();
        Assert.Equal(OptimizeState.Swapping, open.State);
        Assert.Equal((byte)'O', TempLibrary.First(open.Original!));
        Assert.Equal(1, _h.Service.Status().Totals.Interrupted);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // The original went back, and both films were then optimized in the ordinary way.
        Assert.Equal(0, _h.Service.Status().Totals.Interrupted);
        Assert.Equal((byte)'N', TempLibrary.First(first.Path!));
        Assert.Equal((byte)'N', TempLibrary.First(second.Path!));
        Assert.Equal(2000, new FileInfo(_h.Journal.All().Last(r => r.Source == first.Path).Original!).Length);
    }

    [Fact]
    public async Task TurnedOff_UndoAndDeletingOriginalsStillWork()
    {
        var heat = _h.Film("Heat (1995)");
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var records = _h.Journal.All();
        _h.Config = new PluginConfiguration();

        var (_, problem) = _h.Service.Undo(records.Single(r => r.Source == heat.Path).Id);
        var deleted = _h.Service.DeleteOriginals(null, _h.Service.Status().Totals.OriginalsSet)!;

        Assert.Null(problem);
        Assert.Equal((byte)'O', TempLibrary.First(heat.Path!));
        Assert.Equal(1, deleted.Deleted);
    }

    // Two requests at once.
    [Fact]
    public async Task ManyUndosAtOnce_PutTheOriginalBackOnce_AndLoseNothing()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var id = _h.Journal.All().Single().Id;
        using var go = new ManualResetEventSlim();
        var undos = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                go.Wait();
                return _h.Service.Undo(id);
            }))
            .ToList();

        go.Set();
        var all = await Task.WhenAll(undos);

        Assert.Single(all, r => r.Problem is null);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(1000, new FileInfo(film.Path!).Length);
        Assert.Equal(OptimizeState.Undone, _h.Journal.All().Single().State);
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(_h.Library.Root, ".lumen"), "*", SearchOption.AllDirectories), f => !f.EndsWith(".ignore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeletingEveryOriginal_IsRefused_WhenTheyAreNoLongerTheOnesTheAdminAgreedTo()
    {
        var heat = _h.Film("Heat (1995)");
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var shown = _h.Service.Status().Totals;
        var controller = Controller(Substitute.For<ITaskManager>());

        // Since the page loaded, one original was put back and a run kept another: as many as before, but not the same.
        Assert.Null(_h.Service.Undo(_h.Journal.All().Single(r => r.Source == heat.Path).Id).Problem);
        _h.Film("Thief (1981)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var now = _h.Service.Status().Totals;
        var originals = _h.Journal.All().Where(r => r.OriginalKept).Select(r => r.Original!).ToList();
        Assert.Equal((2, 2), (shown.OriginalsKept, now.OriginalsKept));
        Assert.NotEqual(shown.OriginalsSet, now.OriginalsSet);

        Assert.Null(_h.Service.DeleteOriginals(null, shown.OriginalsSet));
        Assert.IsType<ConflictObjectResult>(controller.DeleteOriginals(null, shown.OriginalsSet).Result);
        Assert.IsType<BadRequestObjectResult>(controller.DeleteOriginals(null, null).Result);
        Assert.All(originals, o => Assert.True(File.Exists(o)));

        var deleted = controller.DeleteOriginals(null, now.OriginalsSet).Value!;

        Assert.Equal(2, deleted.Deleted);
        Assert.All(originals, o => Assert.False(File.Exists(o)));
    }

    [Fact]
    public async Task DeletingReplacedOnes_TakesOnlyWhatOneQuestionNamed_EachWithTheFileThatWasShown()
    {
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        var controller = Controller(Substitute.For<ITaskManager>());
        var asked = Assert.Single(controller.DeleteOriginals(null, _h.Service.Status().Totals.OriginalsSet).Value!.Replaced!);

        Assert.IsType<BadRequestObjectResult>(controller.HoldReplaced(null).Result);
        Assert.IsType<BadRequestObjectResult>(controller.HoldReplaced([]).Result);
        Assert.IsType<BadRequestObjectResult>(controller.HoldReplaced([asked with { Seen = string.Empty }]).Result);
        Assert.IsType<BadRequestObjectResult>(controller.HoldReplaced([asked with { Id = string.Empty }]).Result);
        Assert.IsType<BadRequestObjectResult>(controller.HoldReplaced(Enumerable.Repeat(asked, OptimizeService.ReplacedPerQuestion + 1).ToList()).Result);
        Assert.True(File.Exists(record.Original));

        // Held, not deleted; and kept after all on asking.
        var held = controller.HoldReplaced([asked]).Value!;
        Assert.Equal((0, 1), (held.Deleted, held.Held));
        Assert.True(File.Exists(record.Original));
        Assert.Equal(1, _h.Service.Status().Totals.OriginalsHeld);
        Assert.Equal(0, controller.KeepOriginals().Value!.Totals.OriginalsHeld);
        Assert.False(_h.Journal.Find(record.Id)!.Held);
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    // What the page can reach.
    [Fact]
    public void OldResultsThatCanStillBeUndoneOrTriedAgain_AreCounted_AndListedOnAsking()
    {
        _h.Journal.Save(Result("old", OptimizeState.Done, TestData.Now.AddDays(-40)));
        _h.Journal.Save(Result("bigger", OptimizeState.NoSaving, TestData.Now.AddDays(-39)));

        // Nothing more can be done with these: their originals are deleted.
        _h.Journal.SaveAll(Enumerable.Range(0, OptimizeService.RecentCount + 1).Select(i => Result("n" + i, OptimizeState.Done, TestData.Now.AddMinutes(-i)) with { OriginalDeletedAt = TestData.Now }).ToList());

        var latest = _h.Service.Status();
        var all = Controller(Substitute.For<ITaskManager>()).Status(true).Value!;

        Assert.Equal(OptimizeService.RecentCount, latest.Recent.Count);
        Assert.DoesNotContain(latest.Recent, r => r.Id is "old" or "bigger");
        Assert.Equal((1, 1), (latest.Totals.Undoable, latest.Totals.Retryable));
        Assert.Equal((2, 0), (latest.More, all.More));
        Assert.Equal(OptimizeService.RecentCount + 2, all.Recent.Count);
        Assert.True(all.Recent.Single(r => r.Id == "old").CanUndo);
        Assert.True(all.Recent.Single(r => r.Id == "bigger").CanRetry);
    }

    [Fact]
    public void AFilesTries_AreListedTogether_NewestFirst_HoweverOld()
    {
        // Tried long ago and again just now, with more files in between than the page lists.
        var first = Result("first", OptimizeState.Failed, TestData.Now.AddDays(-40));
        _h.Journal.Save(first);
        _h.Journal.SaveAll(Enumerable.Range(0, OptimizeService.RecentCount + 5).Select(i => Result("n" + i, OptimizeState.Done, TestData.Now.AddDays(-1).AddMinutes(-i))).ToList());
        _h.Journal.Save(first with { Id = "again", State = OptimizeState.Done, At = TestData.Now });

        var recent = _h.Service.Status().Recent;

        Assert.Equal(["again", "first", "n0"], recent.Take(3).Select(r => r.Id));
        Assert.Equal(OptimizeService.RecentCount, recent.Select(r => r.File).Distinct().Count());
        Assert.Equal(recent[0].File, recent[1].File);
        Assert.NotEqual(recent[0].File, recent[2].File);
    }

    [Fact]
    public void AnOlderFileThatIsUnsettled_StaysListed_BehindNewerResults()
    {
        var old = TestData.Now.AddDays(-40);
        var failed = Result("failed", OptimizeState.Failed, old);
        _h.Journal.SaveAll([
            failed,
            Result("larger", OptimizeState.NoSaving, old),
            Result("swap", OptimizeState.Swapping, old),
            Result("undoing", OptimizeState.Done, old) with { Undoing = true },
            Result("undone", OptimizeState.Undone, old) with { Retry = true },
        ]);
        FillRecent(_h.Journal);

        string[] Older(bool all) => _h.Service.Status(all).Recent.Skip(OptimizeService.RecentCount).Select(r => r.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["failed", "swap", "undoing", "undone"], Older(all: false));
        Assert.Equal(["failed", "larger", "swap", "undoing", "undone"], Older(all: true));

        // Marked to be tried again it stays, and says so.
        _h.Journal.Save(failed with { Retry = true });
        Assert.True(_h.Service.Status().Recent.Single(r => r.Id == "failed").Retry);
    }

    [Fact]
    public void OlderFailures_AreListedUpToALimit_AndAllOnAsking()
    {
        _h.Journal.SaveAll(Enumerable.Range(0, OptimizeService.RecentCount + 3).Select(i => Result("f" + i, OptimizeState.Failed, TestData.Now.AddDays(-40).AddMinutes(-i))).ToList());
        FillRecent(_h.Journal);

        var status = _h.Service.Status();

        Assert.Equal(2 * OptimizeService.RecentCount, status.Recent.Count);
        Assert.Equal(OptimizeService.RecentCount + 3, status.Totals.Retryable);
        Assert.Equal((2 * OptimizeService.RecentCount) + 3, _h.Service.Status(true).Recent.Count);
    }

    [Fact]
    public void OlderFilesThatWait_DoNotCrowdOutTheOnesThatFailed()
    {
        // The failures are the oldest of all.
        List<OptimizeRecord> Many(string id, bool retry, int days) => Enumerable.Range(0, OptimizeService.RecentCount + 3)
            .Select(i => Result(id + i, OptimizeState.Failed, TestData.Now.AddDays(-days).AddMinutes(-i)) with { Retry = retry }).ToList();
        _h.Journal.SaveAll(Many("failed", false, 50));
        _h.Journal.SaveAll(Many("waiting", true, 40));
        FillRecent(_h.Journal);

        var status = _h.Service.Status();

        Assert.Equal(OptimizeService.RecentCount, status.Recent.Count(r => r.Id.StartsWith("failed", StringComparison.Ordinal)));
        Assert.Equal(OptimizeService.RecentCount, status.Recent.Count(r => r.Id.StartsWith("waiting", StringComparison.Ordinal)));
        Assert.Equal((6, 0), (status.More, _h.Service.Status(true).More));
    }

    [Theory]
    [InlineData(OptimizeState.NoSaving, false, 1, true)]
    [InlineData(OptimizeState.NoSaving, true, 1, true)]
    [InlineData(OptimizeState.Undone, true, 47, true)]
    [InlineData(OptimizeState.Undone, true, 23, false)]
    [InlineData(OptimizeState.Failed, false, 47, true)]
    [InlineData(OptimizeState.Failed, false, 23, false)]
    public async Task AFileWithItsOriginalInPlace_IsGone_ThoughNotRightAfterItWasMovedBack(OptimizeState state, bool retry, int hoursAgo, bool gone)
    {
        // A failure here is one whose swap was undone, so its file was moved too: Jellyfin gets a day to see it again.
        var moved = state != OptimizeState.NoSaving;
        _h.Journal.Save(Result("r", state, TestData.Now.AddHours(-hoursAgo)) with { Retry = retry, SourcePrint = moved ? "print" : null });
        await _h.Storage.GetScanAsync(true, CancellationToken.None);

        var shown = _h.Service.Status().Recent.Single();

        Assert.Equal((gone, !gone && retry, !gone && !retry), (shown.Gone, shown.Retry, shown.CanRetry));
        var (found, problem) = _h.Service.Retry("r");
        Assert.True(found);
        if (gone)
        {
            Assert.Contains("nothing to try again", problem, StringComparison.Ordinal);
            Assert.Equal(retry, _h.Journal.Find("r")!.Retry);
            Assert.IsType<ConflictObjectResult>(Controller(Substitute.For<ITaskManager>()).Retry("r").Result);
        }
        else
        {
            Assert.Null(problem);
        }
    }

    [Fact]
    public async Task AFileIsLookedForInTheLatestScan()
    {
        var failed = Result("failed", OptimizeState.Failed, TestData.Now.AddDays(-2));
        _h.Journal.Save(failed);
        var film = _h.Film() with { Path = failed.Source, Size = failed.SourceSize };
        await _h.Storage.GetScanAsync(true, CancellationToken.None);
        Assert.True(_h.Service.Status().Recent.Single().Gone);

        _h.Scanner.Files.Add(film);
        await _h.Storage.GetScanAsync(true, CancellationToken.None);
        Assert.False(_h.Service.Status().Recent.Single().Gone);

        _h.Scanner.Files.Clear();
        await _h.Storage.GetScanAsync(true, CancellationToken.None);
        Assert.True(_h.Service.Status().Recent.Single().Gone);
    }

    [Fact]
    public void OnlyATryThatStillWaitsItsWeek_SaysToPressTryAgain()
    {
        var first = Result("first", OptimizeState.Failed, TestData.Now.AddDays(-3)) with { Retry = true, RetryAfter = TestData.Now.AddDays(4), Reason = "FFmpeg didn't start." + OptimizeRules.PacedNote };
        _h.Journal.Save(first);
        Assert.EndsWith(OptimizeRules.PacedNote, _h.Service.Status().Recent.Single().Reason, StringComparison.Ordinal);

        _h.Journal.Save(first with { Id = "second", State = OptimizeState.Done, Retry = false, RetryAfter = null, Reason = null, At = TestData.Now });

        Assert.Equal("FFmpeg didn't start.", _h.Service.Status().Recent.Single(r => r.Id == "first").Reason);
    }

    [Theory]
    [InlineData(1000L, 1, false)]
    [InlineData(null, 1, false)]
    [InlineData(900L, 1, true)]
    [InlineData(900L, -1, false)]
    [InlineData(-1L, 1, true)]
    [InlineData(-1L, -1, false)]
    public async Task AFailedFile_IsGone_OnceALaterScanDoesNotFindItAsItWas(long? size, int scannedDaysLater, bool gone)
    {
        // The harness's scans are dated TestData.Now. A size of -1: the file isn't there at all.
        var failed = Result("failed", OptimizeState.Failed, TestData.Now.AddDays(-scannedDaysLater));
        _h.Journal.Save(failed);
        var elsewhere = _h.Film();
        if (size != -1)
        {
            _h.Scanner.Files.Add(elsewhere with { Path = failed.Source, Size = size });
        }

        Assert.False(_h.Service.Status().Recent.Single().Gone);
        await _h.Storage.GetScanAsync(true, CancellationToken.None);

        var status = _h.Service.Status();
        var shown = status.Recent.Single();
        Assert.Equal((gone, !gone, gone ? 0 : 1), (shown.Gone, shown.CanRetry, status.Totals.Retryable));
        FillRecent(_h.Journal);
        Assert.Equal(!gone || scannedDaysLater < 0, _h.Service.Status().Recent.Any(r => r.Id == "failed"));
    }

    [Fact]
    public void UndoingAnOlderTry_DoesNotHideWhatTheLastOneCameTo()
    {
        var first = Result("first", OptimizeState.Done, TestData.Now.AddDays(-3));
        _h.Journal.Save(first);
        _h.Journal.Save(first with { Id = "last", State = OptimizeState.Failed, At = TestData.Now.AddDays(-2) });
        var before = _h.Service.Status().Recent;

        // As Undo leaves it: the record keeps its place in the history, with a new time.
        _h.Journal.Save(first with { State = OptimizeState.Undone, At = TestData.Now });
        var after = _h.Service.Status().Recent;

        Assert.Equal(["last", "first"], after.Select(r => r.Id));
        Assert.True(after[0].CanRetry);
        Assert.Equal(before[0].File, after[0].File);
    }

    [Fact]
    public void WhileARunSwapsAFileIn_ItStillReadsAsWaitingToBeTriedAgain()
    {
        var cut = Result("cut", OptimizeState.Failed, TestData.Now.AddDays(-1)) with { Retry = true };
        _h.Journal.Save(cut);
        Assert.True(_h.Activity.TryBegin());
        _h.Journal.Save(cut with { Id = "now", State = OptimizeState.Swapping, Retry = false, At = TestData.Now });

        var shown = _h.Service.Status().Recent.Single();
        Assert.Equal(("cut", true), (shown.Id, shown.Retry));

        _h.Activity.End(null);
        Assert.Equal(["now", "cut"], _h.Service.Status().Recent.Select(r => r.Id));
    }

    [Fact]
    public void AFileTriedOverAndOver_ListsItsLastTries_AndAnyThatCanBeUndone()
    {
        var first = Result("t0", OptimizeState.Done, TestData.Now.AddDays(-90));
        _h.Journal.Save(first);
        _h.Journal.SaveAll(Enumerable.Range(1, 30).Select(i => first with { Id = "t" + i, State = OptimizeState.Failed, At = TestData.Now.AddDays(i - 40) }).ToList());

        var recent = _h.Service.Status().Recent;

        Assert.Equal(["t30", "t29", "t28", "t27", "t26", "t25", "t0"], recent.Select(r => r.Id));
        Assert.All(recent, r => Assert.Equal(31, r.Tries));
    }

    [Fact]
    public void TheTotals_AreOfEachFileOnce_AndOfEveryOriginalStillKept()
    {
        var kept = Result("kept", OptimizeState.Done, TestData.Now) with { SourceSize = 1000, OptimizedSize = 400 };
        var gone = Result("gone", OptimizeState.Done, TestData.Now) with { SourceSize = 500, OptimizedSize = 300, OriginalDeletedAt = TestData.Now };
        var again = gone with { Id = "again", SourceSize = 800, OptimizedSize = 500 };
        var copy = Result("copy", OptimizeState.Done, TestData.Now) with { SourceSize = 70, OptimizedSize = 30, Original = null };
        _h.Journal.SaveAll([kept, gone, again, copy]);

        var totals = _h.Service.Status().Totals;
        Assert.Equal((2, 1800L, 900L, 900L), (totals.Files, totals.Before, totals.After, totals.Saved));
        Assert.Equal((1, 1000L), (totals.OriginalsKept, totals.OriginalsSize));

        // Its first original still there: that one takes up space, and deleting it frees that, but what the file took
        // and takes is unchanged. So with every original deleted the disk holds just what After says.
        _h.Journal.Save(gone with { OriginalDeletedAt = null });
        totals = _h.Service.Status().Totals;
        Assert.Equal((2, 1800L, 900L, 900L), (totals.Files, totals.Before, totals.After, totals.Saved));
        Assert.Equal((2, 1500L), (totals.OriginalsKept, totals.OriginalsSize));
    }

    [Theory]
    [InlineData(OptimizeState.NoSaving, 2000, 0)]
    [InlineData(OptimizeState.Failed, 2000, 0)]
    [InlineData(OptimizeState.Undone, 2000, 0)]
    [InlineData(OptimizeState.Failed, 400, 1)]
    [InlineData(OptimizeState.Swapping, 2000, 1)]
    public void TheTotals_LeaveOutAFile_OnceItsOptimizedVersionWasReplaced(OptimizeState then, long size, int files)
    {
        // A later try at Lumen's own file, still in place, is no sign of that; nor is one that isn't over.
        var done = Result("done", OptimizeState.Done, TestData.Now.AddDays(-2)) with { SourceSize = 1000, OptimizedSize = 400, OriginalDeletedAt = TestData.Now };
        _h.Journal.SaveAll([done, done with { Id = "then", State = then, SourceSize = size, At = TestData.Now }]);

        var totals = _h.Service.Status().Totals;

        Assert.Equal((files, files * 1000L, files * 400L, files * 600L), (totals.Files, totals.Before, totals.After, totals.Saved));
    }

    [Theory]
    [InlineData(OptimizeState.Failed, 2000, 0, 0)]
    [InlineData(OptimizeState.Failed, 400, 1, 1000)]
    [InlineData(OptimizeState.Done, 400, 1, 400)]
    public void TheTotals_FollowAFile_WhoseNameChangedWhenItWasOptimized(OptimizeState then, long size, int files, long before)
    {
        var done = Result("done", OptimizeState.Done, TestData.Now.AddDays(-2)) with { SourceSize = 1000, OptimizedSize = 400, OriginalDeletedAt = TestData.Now };
        var avi = done with { Source = Path.ChangeExtension(done.Final, ".avi") };
        _h.Journal.SaveAll([avi, done with { Id = "then", Source = done.Final, State = then, SourceSize = size, OptimizedSize = 200, At = TestData.Now }]);

        var totals = _h.Service.Status().Totals;

        Assert.Equal((files, before), (totals.Files, totals.Before));
    }

    [Fact]
    public async Task TheStatus_SaysWhichScanItWasComparedWith()
    {
        Assert.Null(_h.Service.Status().ScannedAt);
        var (scan, _) = await _h.Storage.GetScanAsync(true, CancellationToken.None);
        Assert.Equal(scan.Report!.ComputedAt, _h.Service.Status().ScannedAt);
    }

    [Fact]
    public void TryAgain_IsOnlyForAFilesNewestResult()
    {
        // The same file, tried twice: only what the last try came to can be asked for again.
        var earlier = Result("first", OptimizeState.NoSaving, TestData.Now.AddDays(-2));
        _h.Journal.Save(earlier);
        _h.Journal.Save(earlier with { Id = "second", State = OptimizeState.Failed, At = TestData.Now.AddDays(-1) });

        var status = _h.Service.Status();

        Assert.False(status.Recent.Single(r => r.Id == "first").CanRetry);
        Assert.True(status.Recent.Single(r => r.Id == "second").CanRetry);

        // An older result marked to be tried again was: it no longer says the file is waiting.
        _h.Journal.Save(earlier with { Retry = true });
        var after = _h.Service.Status().Recent;
        Assert.False(after.Single(r => r.Id == "first").Retry);
        _h.Journal.Save(earlier);
        Assert.Equal(1, status.Totals.Retryable);
        var (found, problem) = _h.Service.Retry("first");
        Assert.True(found);
        Assert.Contains("newer result", problem, StringComparison.Ordinal);
        Assert.False(_h.Journal.Find("first")!.Retry);
        Assert.IsType<ConflictObjectResult>(Controller(Substitute.For<ITaskManager>()).Retry("first").Result);
        Assert.Equal((true, null), _h.Service.Retry("second"));
    }

    [Fact]
    public async Task FilesRunsWereCutShortOn_AreTakenUpOldestFirst()
    {
        // The more there is to save, the sooner a file is tried; among those a run was cut short on it's the one
        // left longest, so the biggest can't be the only one a short night ever gets to.
        var big = _h.Film("Heat (1995)", 3000);
        var small = _h.Film("Ronin (1998)");
        foreach (var (film, at) in new[] { (big, TestData.Now.AddHours(-1)), (small, TestData.Now.AddHours(-2)) })
        {
            var plan = _h.Library.Plan(film.Path!, null);
            _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Failed, film.Size!.Value) with { Id = film.Name, Retry = true, At = at });
        }

        var order = new List<string>();
        _h.Tools.WorkSize = source =>
        {
            order.Add(Path.GetFileNameWithoutExtension(source));
            return 400;
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(["Ronin (1998)", "Heat (1995)"], order);
    }

    [Fact]
    public async Task AnOriginalThatWasOnlyOutOfReach_CanStillBePutBack()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        var away = Path.Combine(_h.Library.Base, "offline.mkv");
        File.Move(record.Original!, away);

        // A run while it's away takes it for deleted.
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.NotNull(_h.Journal.All().Single().OriginalDeletedAt);

        // It comes back, and Undo is asked for before any run has looked again.
        File.Move(away, record.Original!);
        var (found, problem) = _h.Service.Undo(record.Id);

        Assert.Equal((true, null), (found, problem));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Undone, _h.Journal.All().Single().State);
    }

    [Fact]
    public async Task WhileLumensFolderIsOutOfReach_NothingIsTakenForDeletedOrUndone()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        var hidden = Path.Combine(_h.Library.Root, ".lumen");
        var away = Path.Combine(_h.Library.Base, "offline");
        Directory.Move(hidden, away);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(record, _h.Journal.Find(record.Id));
        Directory.Move(away, hidden);
        Assert.Equal((true, null), _h.Service.Undo(record.Id));
    }

    [Fact]
    public async Task TryAgain_PutsAFileBackInLineForTheNextRun()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 1400;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var tried = _h.Service.Status().Recent.Single();
        Assert.Single(_h.Tools.Encodes);
        Assert.True(tried.CanRetry);

        Assert.Equal((true, null), _h.Service.Retry(tried.Id));

        var marked = _h.Service.Status().Recent.Single();
        Assert.Equal((true, false), (marked.Retry, marked.CanRetry));
        _h.Tools.WorkSize = _ => 400;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal(2, _h.Tools.Encodes.Count);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task TryAgainEndpoint_Is404ForAnUnknownResult_And409ForAFinishedOne()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var controller = Controller(Substitute.For<ITaskManager>());

        Assert.IsType<NotFoundResult>(controller.Retry("nope").Result);
        Assert.IsType<ConflictObjectResult>(controller.Retry(_h.Journal.All().Single().Id).Result);
        Assert.False(_h.Journal.All().Single().Retry);
    }

    [Theory]
    [InlineData(false, "Heat (1995)")]
    [InlineData(true, "Ronin (1998)")]
    public async Task AFileARunWasCutShortOn_GoesAfterTheOnesNotYetTried(bool cutShort, string first)
    {
        // The most to save, so first in line until a run has been cut short on it.
        var big = _h.Film("Heat (1995)", 2000);
        _h.Film("Ronin (1998)");
        if (cutShort)
        {
            var plan = _h.Library.Plan(big.Path!, null, id: "cut");
            _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Failed, 2000, 0) with { Id = "cut", Retry = true });
        }

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var order = _h.Tools.Calls.Where(c => c.Contains("-c:v:0")).Select(c => c[c.ToList().IndexOf("-i") + 1]).ToList();
        Assert.Equal(2, order.Count);
        Assert.Contains(first, order[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunStoppedBeforeItStarts_DeletesNoOriginals()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var original = _h.Journal.All().Single().Original!;
        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Service.RunAsync(_progress, cancel.Token));

        Assert.True(File.Exists(original));
        Assert.True(_h.Journal.All().Single().OriginalKept);
    }

    [Fact]
    public async Task CopiesInAnotherFolder_AreNotCountedAsSpaceSaved()
    {
        var film = _h.Film();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeLocation = OptimizeSettings.InFolder, OptimizeFolder = Path.Combine(_h.Library.Base, "Optimized") };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // The library's file is still there, so nothing was freed: 400 bytes more are in use.
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(new OptimizeDoneDto(0, 0, 0, 0, 1, 400, 1, 0), _h.Service.Status().Totals);
    }

    [Fact]
    public async Task ARun_ClearsWorkFilesAnInterruptedRunLeft_AndNothingElseInThatFolder()
    {
        _h.Film();
        var leftover = Path.Combine(_h.Library.Root, ".lumen", "work", Guid.NewGuid().ToString("N") + ".mkv");
        var theirs = Path.Combine(_h.Library.Root, ".lumen", "work", "holiday.mkv");
        TempLibrary.Write(leftover, 900);
        TempLibrary.Write(theirs, 900);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public async Task AnUndoThatCouldNotBeRecorded_IsRecordedAtTheNextRun_AndTheFileIsNotOptimizedAgain()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var id = _h.Journal.All().Single().Id;
        _h.Journal.Fails = record => record.State == OptimizeState.Undone;

        var (_, problem) = _h.Service.Undo(id);

        Assert.Contains("couldn't update its history", problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Done, _h.Journal.All().Single().State);

        _h.Journal.Fails = null;
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(OptimizeState.Undone, _h.Journal.All().Single().State);
        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(new OptimizeDoneDto(0, 0, 0, 0, 0, 0, 0, 0, Retryable: 1), _h.Service.Status().Totals);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"Id\":\"a\",\"Name\":\"Heat (1995)\"}]")]
    public void AHistoryFileThatIsNotAListOfWholeRecords_IsNeverUsedOrOverwritten(string contents)
    {
        var path = Path.Combine(_h.Library.Base, "odd", "optimize.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        var journal = new OptimizeJournal(path, new ListLogger<OptimizeJournal>());

        Assert.False(journal.Usable);
        Assert.Empty(journal.All());
        Assert.Throws<IOException>(() => journal.Save(Result("a", OptimizeState.NoSaving, TestData.Now)));
        Assert.Equal(contents, File.ReadAllText(path));
    }

    /// <summary>Takes the video stream's own length out of a made-up ffprobe answer.</summary>
    private static string WithoutVideoLength(string json)
    {
        const string Length = "\"duration\":\"120\",\"pix_fmt\"";
        Assert.Contains(Length, json, StringComparison.Ordinal);
        return json.Replace(Length, "\"pix_fmt\"", StringComparison.Ordinal);
    }

    /// <summary>Adds fields to the video stream of a made-up ffprobe answer.</summary>
    private static string WithVideo(string json, string fields) =>
        json.Replace("\"pix_fmt\":\"yuv420p\"", "\"pix_fmt\":\"yuv420p\"," + fields, StringComparison.Ordinal);

    /// <summary>As many newer results as the page lists.</summary>
    private static void FillRecent(RecordingJournal journal) => journal.SaveAll(Enumerable.Range(0, OptimizeService.RecentCount)
        .Select(i => Result("n" + i, OptimizeState.Done, TestData.Now.AddHours(-1).AddMinutes(-i)))
        .ToList());

    private static OptimizeRecord Result(string id, OptimizeState state, DateTimeOffset at) => new(
        id,
        Guid.NewGuid(),
        id,
        $"/m/{id}.mkv",
        $"/m/{id}.mkv",
        $"/m/.lumen/originals/{id}.mkv",
        $"/m/.lumen/work/{id}.mkv",
        1000,
        400,
        "h264",
        "hevc",
        "libx265",
        state,
        null,
        at);

    /// <summary>Leaves a film as a crash between a swap's two moves does: the original aside, the new file still in
    /// the work folder, and the swap on record as begun.</summary>
    private void Interrupt(StorageFile film)
    {
        var plan = _h.Library.Plan(film.Path!, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(film.Path!, plan.Original!);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping));
    }

    private Task<FileOutcome> Run(StorageFile film, OptimizeSettings? settings = null, EncoderChoice? choice = null, CancellationToken token = default) =>
        _h.Runner.RunAsync(film, settings ?? TempLibrary.InLibrary, choice ?? OptimizeHarness.Software, _ => { }, token);

    private void AssertOriginalInPlace(StorageFile film, int size = 1000)
    {
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(size, new FileInfo(film.Path!).Length);
        var hidden = Path.Combine(_h.Library.Root, ".lumen");
        Assert.False(Directory.Exists(Path.Combine(hidden, "originals")));
        Assert.True(!Directory.Exists(Path.Combine(hidden, "work")) || !Directory.EnumerateFiles(Path.Combine(hidden, "work")).Any());
        Assert.DoesNotContain(_h.Journal.Saves, s => s.State is OptimizeState.Swapping or OptimizeState.Done);
        Assert.Empty(_h.Host.Changed);
    }

    private OptimizeController Controller(ITaskManager tasks) => new(_h.Storage, _h.ConfigStore, _h.Service, _h.Journal, tasks, _h.Compare);

    private sealed class Progress : IProgress<double>
    {
        public void Report(double value)
        {
        }
    }
}
