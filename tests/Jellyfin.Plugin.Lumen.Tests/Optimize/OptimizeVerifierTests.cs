using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class OptimizeVerifierTests
{
    private static readonly MediaFacts Source = new(7200, "h264", 1920, 1080, 8, ["eac3", "aac"], 2, false);
    private static readonly MediaFacts Good = Source with { VideoCodec = "hevc", Marked = true, VideoSeconds = 7200 };

    [Theory]
    [InlineData(1000L, 400L, SizeVerdict.Smaller)]
    [InlineData(1000L, 999L, SizeVerdict.Smaller)]
    [InlineData(1000L, 1000L, SizeVerdict.Equal)]
    [InlineData(1000L, 1001L, SizeVerdict.Larger)]
    [InlineData(1000L, 5000L, SizeVerdict.Larger)]
    [InlineData(null, 400L, SizeVerdict.Unknown)]
    [InlineData(1000L, null, SizeVerdict.Unknown)]
    [InlineData(null, null, SizeVerdict.Unknown)]
    [InlineData(1000L, 0L, SizeVerdict.Unknown)]
    [InlineData(0L, 400L, SizeVerdict.Unknown)]
    [InlineData(1000L, -1L, SizeVerdict.Unknown)]
    [InlineData(-1L, -2L, SizeVerdict.Unknown)]
    public void OnlyAKnownSmallerSize_IsSmaller(long? original, long? optimized, SizeVerdict expected)
    {
        Assert.Equal(expected, OptimizeVerifier.CompareSizes(original, optimized));
    }

    [Fact]
    public void AFaithfulReencode_PassesEveryCheck()
    {
        var checks = OptimizeVerifier.Check(Source, Good, "hevc", 0);

        Assert.Equal(["Readable", "Video", "Picture", "Duration", "Video length", "Audio", "Subtitles", "Decode"], checks.Select(c => c.Name));
        Assert.All(checks, c => Assert.True(c.Passed, c.Detail));
        Assert.Null(OptimizeVerifier.Failure(checks));
    }

    [Fact]
    public void AnUnreadableFile_FailsOutright()
    {
        var checks = OptimizeVerifier.Check(Source, null, "hevc", 0);

        Assert.Equal("Readable", Assert.Single(checks).Name);
        Assert.NotNull(OptimizeVerifier.Failure(checks));
    }

    [Fact]
    public void TheWrongCodec_Fails()
    {
        AssertFails("Video", Good with { VideoCodec = "h264" });
        AssertFails("Video", Good with { VideoCodec = null });
    }

    [Fact]
    public void AChangedPicture_Fails()
    {
        AssertFails("Picture", Good with { Width = 1280, Height = 720 });
        AssertFails("Picture", Good with { BitDepth = 10 });
        AssertFails("Picture", Good with { BitDepth = null });
    }

    [Fact]
    public void APictureOfUnknownSize_CannotBeCompared_SoFails()
    {
        var checks = OptimizeVerifier.Check(Source with { Width = 0, Height = 0 }, Good with { Width = 0, Height = 0 }, "hevc", 0);

        Assert.False(checks.Single(c => c.Name == "Picture").Passed);
    }

    [Theory]
    [InlineData(7200, true)]
    [InlineData(7270, true)]
    [InlineData(7130, true)]
    [InlineData(7273, false)]
    [InlineData(7100, false)]
    [InlineData(3600, false)]
    public void TheRunningTime_MustBeWithinOnePercent(double seconds, bool passes)
    {
        var checks = OptimizeVerifier.Check(Source, Good with { Seconds = seconds }, "hevc", 0);

        Assert.Equal(passes, checks.Single(c => c.Name == "Duration").Passed);
    }

    [Fact]
    public void AShortClip_IsAllowedHalfASecondOfContainerRounding()
    {
        var clip = Source with { Seconds = 2.0 };

        Assert.Null(OptimizeVerifier.Failure(OptimizeVerifier.Check(clip, Good with { Seconds = 2.4 }, "hevc", 0)));
        Assert.NotNull(OptimizeVerifier.Failure(OptimizeVerifier.Check(clip, Good with { Seconds = 2.6 }, "hevc", 0)));
    }

    [Fact]
    public void AnUnknownRunningTime_Fails()
    {
        AssertFails("Duration", Good with { Seconds = null });
        Assert.False(OptimizeVerifier.Check(Source with { Seconds = null }, Good, "hevc", 0).Single(c => c.Name == "Duration").Passed);
    }

    [Fact]
    public void ALostOrChangedAudioTrack_Fails()
    {
        AssertFails("Audio", Good with { AudioCodecs = ["eac3"] });
        AssertFails("Audio", Good with { AudioCodecs = ["aac", "eac3"] });
        AssertFails("Audio", Good with { AudioCodecs = ["eac3", "ac3"] });
    }

    [Fact]
    public void ALostSubtitleTrack_Fails()
    {
        AssertFails("Subtitles", Good with { Subtitles = 1 });
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(37, false)]
    [InlineData(null, false)]
    public void TheNewFile_MustDecodeToTheEndWithoutErrors(int? errors, bool passes)
    {
        var checks = OptimizeVerifier.Check(Source, Good, "hevc", errors);

        Assert.Equal(passes, checks.Single(c => c.Name == "Decode").Passed);
    }

    private static void AssertFails(string check, MediaFacts output)
    {
        var checks = OptimizeVerifier.Check(Source, output, "hevc", 0);

        Assert.False(checks.Single(c => c.Name == check).Passed);
        Assert.NotNull(OptimizeVerifier.Failure(checks));
    }
}
