using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;
using static Jellyfin.Plugin.Lumen.Tests.Optimize.OptimizeTestData;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class OptimizeRulesTests
{
    // Two hours at 1 Mbps is 900 MB; the soundtrack is on top.
    [Theory]
    [InlineData(1920, 1080, 8, true)]
    [InlineData(1920, 1080, 8.1, false)]
    [InlineData(1920, 800, 8, true)]
    [InlineData(1280, 720, 4, true)]
    [InlineData(1280, 720, 4.1, false)]
    [InlineData(720, 480, 4, true)]
    [InlineData(3840, 2160, 16, true)]
    [InlineData(3840, 1600, 16.1, false)]
    public void AFileIsLeftAlone_WhenItsVideoIsWithinTheRateForItsSize_WhateverItsSoundtracksWeigh(int width, int height, double mbps, bool within)
    {
        var settings = OptimizeSettings.From(new PluginConfiguration());
        var film = File(size: (long)((mbps + 3) * 900_000_000), width: width, height: height, audioBitrate: 3_000_000);

        Assert.Equal(within, OptimizeRules.WithinLimit(film, settings));
    }

    [Fact]
    public void AFileThatIsMostlySoundtracks_IsStillJudgedByItsVideo()
    {
        var settings = OptimizeSettings.From(new PluginConfiguration());

        // 7 Mbps of video under 10 of audio; and an audio rate that can't be right, which hides nothing.
        Assert.True(OptimizeRules.WithinLimit(File(size: 17 * 900_000_000L, audioBitrate: 10_000_000), settings));
        Assert.False(OptimizeRules.WithinLimit(File(size: 17 * 900_000_000L, audioBitrate: 900_000_000), settings));
    }

    [Fact]
    public void NoRate_LeavesNoFileAlone_AndNeitherDoesAFileOfUnknownLength()
    {
        var any = OptimizeSettings.From(new PluginConfiguration { OptimizeHdMbps = 0, OptimizeUhdMbps = 0 });

        Assert.False(OptimizeRules.WithinLimit(File(size: 1), any));
        Assert.False(OptimizeRules.WithinLimit(File(size: 1, width: 1280, height: 720), any));
        Assert.False(OptimizeRules.WithinLimit(File(size: 1, width: 3840, height: 2160), any));
        Assert.False(OptimizeRules.WithinLimit(File(seconds: null), OptimizeSettings.From(new PluginConfiguration())));
    }

    [Fact]
    public void ABigH264Film_IsACandidateForHevc_AndComesOutSmaller()
    {
        var decision = OptimizeRules.Decide(File(), OptimizeSettings.Hevc, OptimizeSettings.Standard);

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
        Assert.Equal(expected, OptimizeRules.Decide(File(codec: codec), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
    }

    [Theory]
    [InlineData("hevc", OptimizeSkip.AlreadyEfficient)]
    [InlineData("h264", OptimizeSkip.AlreadyEfficient)]
    [InlineData("av1", OptimizeSkip.AlreadyEfficient)]
    [InlineData("mpeg2video", OptimizeSkip.None)]
    public void ForH264_NothingAsEfficientOrBetterIsEverReencoded(string codec, OptimizeSkip expected)
    {
        Assert.Equal(expected, OptimizeRules.Decide(File(codec: codec), OptimizeSettings.H264, OptimizeSettings.Standard).Skip);
    }

    [Fact]
    public void AnOlderCodec_ShrinksMoreThanH264Does()
    {
        var fromH264 = OptimizeRules.Decide(File(codec: "h264"), OptimizeSettings.Hevc, OptimizeSettings.Standard).EstimatedSize;
        var fromMpeg2 = OptimizeRules.Decide(File(codec: "mpeg2video"), OptimizeSettings.Hevc, OptimizeSettings.Standard).EstimatedSize;

        Assert.True(fromMpeg2 < fromH264);
    }

    [Fact]
    public void HdrAndDolbyVision_AreLeftAlone()
    {
        Assert.Equal(OptimizeSkip.Hdr, OptimizeRules.Decide(File(hdr: "HDR10", bitDepth: 10), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.Equal(OptimizeSkip.Hdr, OptimizeRules.Decide(File(hdr: "Dolby Vision", bitDepth: 10), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
    }

    [Fact]
    public void InterlacedVideo_IsLeftAlone()
    {
        Assert.Equal(OptimizeSkip.Interlaced, OptimizeRules.Decide(File(codec: "mpeg2video", interlaced: true), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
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
        var decision = OptimizeRules.Decide(File(codec: "mpeg2video", path: path), OptimizeSettings.Hevc, OptimizeSettings.Standard);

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
        Assert.Equal(OptimizeSkip.TooSmall, OptimizeRules.Decide(File(size: OptimizeRules.MinSize - 1, seconds: 60), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.True(OptimizeRules.Decide(File(size: OptimizeRules.MinSize, seconds: 60), OptimizeSettings.Hevc, OptimizeSettings.Standard).Eligible);
    }

    [Theory]
    [InlineData(8, OptimizeSkip.None)]
    [InlineData(10, OptimizeSkip.HighBitDepth)]
    [InlineData(null, OptimizeSkip.HighBitDepth)]
    public void H264_IsOnlyFor8BitSources(int? bitDepth, OptimizeSkip expected)
    {
        Assert.Equal(expected, OptimizeRules.Decide(File(codec: "mpeg2video", bitDepth: bitDepth), OptimizeSettings.H264, OptimizeSettings.Standard).Skip);

        // HEVC keeps 10 bits, so the depth doesn't matter there.
        Assert.True(OptimizeRules.Decide(File(codec: "mpeg2video", bitDepth: bitDepth), OptimizeSettings.Hevc, OptimizeSettings.Standard).Eligible);
    }

    [Fact]
    public void AFileAlreadyAtFewBitsForItsPicture_IsCompact()
    {
        // 1080p for two hours at 1 bit per pixel per second is 1.8662 GB: just under is compact, just over a candidate.
        const long atFloor = (long)(1920 * 1080 * 1.0 * 7200 / 8);

        Assert.Equal(OptimizeSkip.AlreadyCompact, OptimizeRules.Decide(File(size: atFloor - 1), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.True(OptimizeRules.Decide(File(size: atFloor), OptimizeSettings.Hevc, OptimizeSettings.Standard).Eligible);

        // H.264 needs twice the bits to be worth trying.
        Assert.Equal(OptimizeSkip.AlreadyCompact, OptimizeRules.Decide(File(codec: "mpeg2video", size: (2 * atFloor) - 1), OptimizeSettings.H264, OptimizeSettings.Standard).Skip);
    }

    [Fact]
    public void TheEstimate_NeverGoesUnderWhatThePictureNeeds_NorOverTheFile()
    {
        // Just over the floor: 60 % of the video would be under it, so the estimate stops at the floor.
        const long size = 2 * Gb;
        var decision = OptimizeRules.Decide(File(size: size, audioBitrate: null), OptimizeSettings.Hevc, OptimizeSettings.Standard);

        Assert.True(decision.Eligible);
        Assert.Equal((long)(1920 * 1080 * 1.0 * 7200 / 8), decision.EstimatedSize);
        Assert.True(decision.EstimatedSize < size);
    }

    [Fact]
    public void AudioThatClaimsMostOfTheFile_CountsForHalfAtMost()
    {
        var decision = OptimizeRules.Decide(File(size: 4 * Gb, audioBitrate: 100_000_000), OptimizeSettings.Hevc, OptimizeSettings.Standard);

        Assert.True(decision.Eligible);
        Assert.InRange(decision.EstimatedSize, 2 * Gb, 4 * Gb);
    }

    [Fact]
    public void RemoteAndUnprobedFiles_AreNotCandidates()
    {
        Assert.Equal(OptimizeSkip.NoFile, OptimizeRules.Decide(File(path: null), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.Equal(OptimizeSkip.NoFile, OptimizeRules.Decide(File(size: null), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.Equal(OptimizeSkip.NotProbed, OptimizeRules.Decide(File(codec: null), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.Equal(OptimizeSkip.NotProbed, OptimizeRules.Decide(File(width: 0, height: 0), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
        Assert.Equal(OptimizeSkip.NotProbed, OptimizeRules.Decide(File(seconds: null), OptimizeSettings.Hevc, OptimizeSettings.Standard).Skip);
    }

    [Theory]
    [InlineData(OptimizeSettings.Hevc, OptimizeSettings.Standard, 24)]
    [InlineData(OptimizeSettings.Hevc, OptimizeSettings.Higher, 22)]
    [InlineData(OptimizeSettings.Hevc, OptimizeSettings.Highest, 20)]
    [InlineData(OptimizeSettings.H264, OptimizeSettings.Standard, 20)]
    [InlineData(OptimizeSettings.H264, OptimizeSettings.Higher, 18)]
    [InlineData(OptimizeSettings.H264, OptimizeSettings.Highest, 16)]
    public void Quality_GoesByTheCodecAndTheChoice(string codec, string quality, int expected) =>
        Assert.Equal(expected, OptimizeRules.Quality(codec, quality));

    [Fact]
    public void ABetterQuality_IsExpectedToSaveLess_ButTakesUpTheSameFiles()
    {
        long Estimated(string quality)
        {
            var decision = OptimizeRules.Decide(File(size: 4 * Gb), OptimizeSettings.Hevc, quality);
            Assert.True(decision.Eligible);
            return decision.EstimatedSize;
        }

        var (standard, higher, highest) = (Estimated(OptimizeSettings.Standard), Estimated(OptimizeSettings.Higher), Estimated(OptimizeSettings.Highest));

        Assert.True(standard < higher, $"{standard} {higher}");
        Assert.True(higher < highest, $"{higher} {highest}");
        Assert.InRange(highest, 3.5 * Gb, 3.7 * Gb);
    }

    [Fact]
    public void ABetterQuality_IsExpectedToSaveLess_OnASmallFilmToo()
    {
        // Small enough that Standard and Higher both stop at the bits the picture needs.
        long Estimated(string quality) =>
            OptimizeRules.Decide(File(size: 2_400_000_000, audioBitrate: null), OptimizeSettings.Hevc, quality).EstimatedSize;

        Assert.True(Estimated(OptimizeSettings.Standard) < Estimated(OptimizeSettings.Higher));
        Assert.True(Estimated(OptimizeSettings.Higher) < Estimated(OptimizeSettings.Highest));
    }

    [Theory]
    [InlineData("h264", OptimizeSettings.Hevc)]
    [InlineData("mpeg2video", OptimizeSettings.H264)]
    public void NoQuality_IsExpectedToMakeAFileBigger(string from, string to)
    {
        // The smallest file of its length that is taken up at all.
        var least = (long)(OptimizeRules.Floor(to) * 1920 * 1080 * 7200 / 8);

        var decision = OptimizeRules.Decide(File(codec: from, size: least, seconds: 7200), to, OptimizeSettings.Highest);

        Assert.True(decision.Eligible);
        Assert.InRange(decision.EstimatedSize, 1, least);
    }
}
