using Jellyfin.Plugin.Lumen.Optimize;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class OptimizeActivityTests
{
    private readonly FakeTimeProvider _time = new(TestData.Now);
    private readonly OptimizeActivity _activity;

    public OptimizeActivityTests()
    {
        _activity = new OptimizeActivity(_time);
        Assert.True(_activity.TryBegin());
        _activity.Total(3);
    }

    private double? Left => _activity.Snapshot().SecondsLeft;

    [Fact]
    public void TheTimeLeft_IsTheEncodesPaceOverWhatIsLeftOfTheEncode()
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromMinutes(10));

        // A fifth of the encode's share of the bar in ten minutes: four times as long again.
        _activity.Progress(OptimizeActivity.EncodeShare / 5);

        Assert.Equal(40 * 60, Left);

        // It's worked out as it's asked for, so it moves between the encoder's reports.
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(60 * 60, Left);
    }

    [Theory]
    [InlineData(29, 10)]
    [InlineData(600, 0.5)]
    public void TheTimeLeft_IsNotGuessed_FromTheFirstMoments(int seconds, double percent)
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromSeconds(seconds));
        _activity.Progress(percent);

        Assert.Null(Left);
    }

    [Fact]
    public void TheCheck_IsTimedOnItsOwn_NotAtTheEncodesPace()
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromHours(2));
        _activity.Progress(OptimizeActivity.EncodeShare);

        // The new file is read and the original's frames counted before the check moves, which can take minutes:
        // "no time left" isn't said through that.
        Assert.Null(Left);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(Left);

        // The check has just begun: its pace isn't known yet, and the encode's two hours say nothing about it.
        _activity.Progress(86);
        Assert.Null(Left);

        _time.Advance(TimeSpan.FromSeconds(40));
        _activity.Progress(93);

        Assert.Equal(40, Left);
    }

    [Fact]
    public void AnotherEncoderStartingTheFileOver_StartsTheClockOver()
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromMinutes(30));
        _activity.Progress(40);

        _activity.Progress(0);
        _time.Advance(TimeSpan.FromMinutes(1));
        _activity.Progress(8.5);

        Assert.Equal(9 * 60, Left);
    }

    [Fact]
    public void AnEncoderThatHungBeforeItGotAnywhere_IsNotCountedAgainstTheOneThatTookOver()
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromMinutes(5));

        _activity.Progress(0);
        _time.Advance(TimeSpan.FromMinutes(1));
        _activity.Progress(8.5);

        Assert.Equal(9 * 60, Left);
    }

    [Fact]
    public void TheNextFile_StartsTheClockOver()
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromMinutes(30));
        _activity.Progress(40);
        _activity.FileDone();
        Assert.Null(Left);

        _activity.File("Ronin (1998)");
        _time.Advance(TimeSpan.FromMinutes(1));
        _activity.Progress(8.5);

        Assert.Equal(9 * 60, Left);
    }

    [Fact]
    public void NoTimeLeft_WhileWaitingForPlayback_OrOnceTheRunHasEnded()
    {
        _activity.File("Heat (1995)");
        _time.Advance(TimeSpan.FromMinutes(10));
        _activity.Progress(17);
        Assert.NotNull(Left);

        _activity.Paused(true);
        Assert.Null(Left);

        _activity.Paused(false);
        _activity.End(null);
        Assert.Null(Left);
    }
}
