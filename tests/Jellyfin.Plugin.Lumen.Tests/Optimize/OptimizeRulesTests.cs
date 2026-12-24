using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;
using static Jellyfin.Plugin.Lumen.Tests.Optimize.OptimizeTestData;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class OptimizeRulesTests
{
    [Fact]
    public void ABigH264Film_IsACandidateForHevc_AndComesOutSmaller()
    {
        var decision = OptimizeRules.Decide(File(), OptimizeSettings.Hevc);

        Assert.True(decision.Eligible);

        // 640 kbps of audio over two hours is copied (576 MB); the video (11.424 GB) keeps 60 %.
        Assert.Equal(576_000_000 + (long)(11_424_000_000 * 0.6), decision.EstimatedSize);
    }

    [Theory]
    [InlineData("hevc", OptimizeSkip.AlreadyEfficient)]
    [InlineData("HEVC", OptimizeSkip.AlreadyEfficient)]
    [InlineData("av1", OptimizeSkip.AlreadyEfficient)]
    [InlineData("vp9", OptimizeSkip.AlreadyEfficient)]
    [InlineData("h264", OptimizeSkip.None)]
    [InlineData("mpeg2video", OptimizeSkip.None)]
    [InlineData("vc1", OptimizeSkip.None)]
    public void ForHevc_OnlyLessEfficientCodecsAreCandidates(string codec, OptimizeSkip expected)
    {
        Assert.Equal(expected, OptimizeRules.Decide(File(codec: codec), OptimizeSettings.Hevc).Skip);
    }

    [Theory]
    [InlineData("hevc", OptimizeSkip.AlreadyEfficient)]
    [InlineData("h264", OptimizeSkip.AlreadyEfficient)]
    [InlineData("av1", OptimizeSkip.AlreadyEfficient)]
    [InlineData("mpeg2video", OptimizeSkip.None)]
    public void ForH264_NothingAsEfficientOrBetterIsEverReencoded(string codec, OptimizeSkip expected)
    {
        Assert.Equal(expected, OptimizeRules.Decide(File(codec: codec), OptimizeSettings.H264).Skip);
    }

    [Fact]
    public void AnOlderCodec_ShrinksMoreThanH264Does()
    {
        var fromH264 = OptimizeRules.Decide(File(codec: "h264"), OptimizeSettings.Hevc).EstimatedSize;
        var fromMpeg2 = OptimizeRules.Decide(File(codec: "mpeg2video"), OptimizeSettings.Hevc).EstimatedSize;

        Assert.True(fromMpeg2 < fromH264);
    }

    [Fact]
    public void HdrAndDolbyVision_AreLeftAlone()
    {
        Assert.Equal(OptimizeSkip.Hdr, OptimizeRules.Decide(File(hdr: "HDR10", bitDepth: 10), OptimizeSettings.Hevc).Skip);
        Assert.Equal(OptimizeSkip.Hdr, OptimizeRules.Decide(File(hdr: "Dolby Vision", bitDepth: 10), OptimizeSettings.Hevc).Skip);
    }

    [Fact]
    public void InterlacedVideo_IsLeftAlone()
    {
        Assert.Equal(OptimizeSkip.Interlaced, OptimizeRules.Decide(File(codec: "mpeg2video", interlaced: true), OptimizeSettings.Hevc).Skip);
    }

    [Theory]
    [InlineData("/m/Film/VTS_01_1.VOB", true)]
    [InlineData("/m/Film/film.mpg", true)]
    [InlineData("/m/Film/film.mpeg", true)]
    [InlineData("/m/Film/film.iso", true)]
    [InlineData("/m/Film/film.ts", false)]
    [InlineData("/m/Film/film.mkv", false)]
    [InlineData("/m/Film/film.avi", false)]
    public void DvdStyleFilesAndDiscImages_AreLeftAlone(string path, bool left)
    {
        // FFmpeg can miss a track that starts late in one, and no check would show the new file lacks it.
        var decision = OptimizeRules.Decide(File(codec: "mpeg2video", path: path), OptimizeSettings.Hevc);

        Assert.Equal(left ? OptimizeSkip.ProgramStream : OptimizeSkip.None, decision.Skip);
    }

    [Fact]
    public void WhatAFreshProbeFinds_StopsAFileJellyfinsRecordLetThrough()
    {
        var fine = new MediaFacts(7200, "h264", 1920, 1080, 8, ["aac"], 0, false);

        Assert.Null(OptimizeRules.Unfit(fine));
        Assert.Contains("interlaced", OptimizeRules.Unfit(fine with { Interlaced = true }), StringComparison.Ordinal);
        Assert.Contains("HDR", OptimizeRules.Unfit(fine with { Hdr = true }), StringComparison.Ordinal);
        Assert.Contains("DVD-style", OptimizeRules.Unfit(fine with { ProgramStream = true }), StringComparison.Ordinal);
    }

    [Fact]
    public void SmallFiles_AreNotWorthIt()
    {
        Assert.Equal(OptimizeSkip.TooSmall, OptimizeRules.Decide(File(size: OptimizeRules.MinSize - 1, seconds: 60), OptimizeSettings.Hevc).Skip);
        Assert.True(OptimizeRules.Decide(File(size: OptimizeRules.MinSize, seconds: 60), OptimizeSettings.Hevc).Eligible);
    }

    [Theory]
    [InlineData(8, OptimizeSkip.None)]
    [InlineData(10, OptimizeSkip.HighBitDepth)]
    [InlineData(null, OptimizeSkip.HighBitDepth)]
    public void H264_IsOnlyFor8BitSources(int? bitDepth, OptimizeSkip expected)
    {
        Assert.Equal(expected, OptimizeRules.Decide(File(codec: "mpeg2video", bitDepth: bitDepth), OptimizeSettings.H264).Skip);

        // HEVC keeps 10 bits, so the depth doesn't matter there.
        Assert.True(OptimizeRules.Decide(File(codec: "mpeg2video", bitDepth: bitDepth), OptimizeSettings.Hevc).Eligible);
    }

    [Fact]
    public void AFileAlreadyAtFewBitsForItsPicture_IsCompact()
    {
        // 1080p for two hours at 1 bit per pixel per second is 1.8662 GB: just under is compact, just over a candidate.
        const long atFloor = (long)(1920 * 1080 * 1.0 * 7200 / 8);

        Assert.Equal(OptimizeSkip.AlreadyCompact, OptimizeRules.Decide(File(size: atFloor - 1), OptimizeSettings.Hevc).Skip);
        Assert.True(OptimizeRules.Decide(File(size: atFloor), OptimizeSettings.Hevc).Eligible);

        // H.264 needs twice the bits to be worth trying.
        Assert.Equal(OptimizeSkip.AlreadyCompact, OptimizeRules.Decide(File(codec: "mpeg2video", size: (2 * atFloor) - 1), OptimizeSettings.H264).Skip);
    }

    [Fact]
    public void TheEstimate_NeverGoesUnderWhatThePictureNeeds_NorOverTheFile()
    {
        // Just over the floor: 60 % of the video would be under it, so the estimate stops at the floor.
        const long size = 2 * Gb;
        var decision = OptimizeRules.Decide(File(size: size, audioBitrate: null), OptimizeSettings.Hevc);

        Assert.True(decision.Eligible);
        Assert.Equal((long)(1920 * 1080 * 1.0 * 7200 / 8), decision.EstimatedSize);
        Assert.True(decision.EstimatedSize < size);
    }

    [Fact]
    public void AudioThatClaimsMostOfTheFile_CountsForHalfAtMost()
    {
        var decision = OptimizeRules.Decide(File(size: 4 * Gb, audioBitrate: 100_000_000), OptimizeSettings.Hevc);

        Assert.True(decision.Eligible);
        Assert.InRange(decision.EstimatedSize, 2 * Gb, 4 * Gb);
    }

    [Fact]
    public void RemoteAndUnprobedFiles_AreNotCandidates()
    {
        Assert.Equal(OptimizeSkip.NoFile, OptimizeRules.Decide(File(path: null), OptimizeSettings.Hevc).Skip);
        Assert.Equal(OptimizeSkip.NoFile, OptimizeRules.Decide(File(size: null), OptimizeSettings.Hevc).Skip);
        Assert.Equal(OptimizeSkip.NotProbed, OptimizeRules.Decide(File(codec: null), OptimizeSettings.Hevc).Skip);
        Assert.Equal(OptimizeSkip.NotProbed, OptimizeRules.Decide(File(width: 0, height: 0), OptimizeSettings.Hevc).Skip);
        Assert.Equal(OptimizeSkip.NotProbed, OptimizeRules.Decide(File(seconds: null), OptimizeSettings.Hevc).Skip);
    }

    [Fact]
    public void Quality_IsTransparentForEachCodec()
    {
        Assert.Equal(24, OptimizeRules.Quality(OptimizeSettings.Hevc));
        Assert.Equal(20, OptimizeRules.Quality(OptimizeSettings.H264));
    }
}
