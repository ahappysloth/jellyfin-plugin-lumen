using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Diagnostics;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Api;

public sealed class PlaybackProblemsControllerTests : IDisposable
{
    private const string Device = "alices-browser";
    private const string Session = "0123456789abcdef0123456789abcdef";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lumen-playback-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger<PlaybackProblemStore> _log = new();
    private readonly FakeTimeProvider _time = new(TestData.Now);
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly ILibraryManager _library = Substitute.For<ILibraryManager>();
    private readonly User _alice = TestData.User();
    private readonly Movie _movie = new() { Id = Guid.NewGuid(), Name = "Dune\nPart Two", ProductionYear = 2024 };
    private readonly PlaybackProblemStore _store;
    private readonly PlaybackProblemLimiter _limiter;
    private readonly PlaybackEvents _events;

    public PlaybackProblemsControllerTests()
    {
        _store = NewStore();
        _limiter = new PlaybackProblemLimiter(_time);
        _events = new PlaybackEvents(_time);
        _users.GetUserById(_alice.Id).Returns(_alice);
        _library.GetItemById<BaseItem>(_movie.Id, _alice).Returns(_movie);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void AReport_IsStoredWithWhoAndWhat_AndReadsAsOneLineInTheLog()
    {
        Assert.IsType<NoContentResult>(Create(_alice.Id).Report(Report("notRetried")));

        var problem = Assert.Single(_store.GetAll());
        Assert.Equal((_alice.Id, "alice", _movie.Id, TestData.Now), (problem.UserId, problem.User, problem.ItemId, problem.At));
        var (level, message, _) = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal(
            "Playback problem: Dune Part Two (2024), alice, Chrome 143, Windows. The device's decoder failed (PIPELINE_ERROR_DECODE) at 0:00 before the first frame. "
            + "DirectPlay / mkv / hevc 10-bit HDR10 3840x2160 / eac3 6 ch. Result: no further stream started.",
            message);
    }

    [Fact]
    public void ALaterReport_UpdatesTheProblem_AndLogsOnlyHowItEnded()
    {
        var id = Guid.NewGuid();
        Create(_alice.Id).Report(Report("checking", id));
        _time.Advance(TimeSpan.FromSeconds(3));
        Create(_alice.Id).Report(Report("retrying", id));
        Assert.Single(_log.Entries);
        Create(_alice.Id).Report(Report("recovered", id) with { Now = "Transcode, av1 (converted, nvenc)" });

        var problem = Assert.Single(_store.GetAll());
        Assert.Equal(("recovered", TestData.Now), (problem.Outcome, problem.At));
        Assert.Equal(2, _log.Entries.Count);
        Assert.EndsWith("Result: another stream played (Transcode, av1 (converted, nvenc)).", _log.Entries[1].Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://nas:8096/Videos/1/stream?ApiKey=secret")]
    [InlineData("/mnt/media/secret.mkv")]
    [InlineData(@"C:\media\secret.mkv")]
    [InlineData("hevc\nsecret")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("hevc\n")]
    [InlineData("secret.mkv")]
    [InlineData("nas.secret.example")]
    [InlineData("192.168.1.20")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    public void Addresses_Paths_AndLineBreaks_AreLeftOut(string value)
    {
        var failure = Failure() with { Code = value, Method = value, Container = value, Video = value, Audio = value, Subtitles = value, Sent = value, Decoder = value };
        Create(_alice.Id).Report(Report("notRetried") with { Device = value, Now = value, Failures = [failure] });

        var problem = Assert.Single(_store.GetAll());
        Assert.Equal("Unknown device", problem.Device);
        Assert.Null(problem.Now);
        Assert.Equal(new PlaybackFailure("decoder", null, 0, true, 1, null, null, null, null, null, null, null, true, true), Assert.Single(problem.Failures));
        Assert.DoesNotContain("secret", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", null)]
    [InlineData("Movie.2021.mkv", null)]
    [InlineData("MediaError 4", "MediaError 4")]
    [InlineData("DECODER_INIT_FAILED", "DECODER_INIT_FAILED")]
    public void AnErrorsName_IsOnlyAName(string code, string? kept)
    {
        Create(_alice.Id).Report(Report("notRetried") with { Failures = [Failure() with { Code = code, Method = code }] });

        var failure = Assert.Single(Assert.Single(_store.GetAll()).Failures);
        Assert.Equal((kept, null), (failure.Code, failure.Method));
    }

    [Theory]
    [InlineData("SHIELD Android TV, Lumen TV on Android 8.1.0", "H.264 8-bit 1920x1080", "OMX.Nvidia.h265.decode")]
    [InlineData("Chrome 143, Windows", "avc1.640028 1920x1080", "c2.android.hevc.decoder")]
    [InlineData("Unknown browser", "mp4a.40.2 2 ch", null)]
    public void NamesWithDots_AreKept_WhereTheyBelong(string device, string video, string? decoder)
    {
        Create(_alice.Id).Report(Report("notRetried") with { Device = device, Failures = [Failure() with { Video = video, Decoder = decoder }] });

        var problem = Assert.Single(_store.GetAll());
        var failure = Assert.Single(problem.Failures);
        Assert.Equal((device, video, decoder), (problem.Device, failure.Video, failure.Decoder));
    }

    [Theory]
    [InlineData(65, " at 1:05")]
    [InlineData(3725, " at 1:02:05")]
    [InlineData(90_061, " at 25:01:01")]
    public void ThePosition_IsReadable_PastADayToo(int seconds, string expected)
    {
        Create(_alice.Id).Report(Report("notRetried") with { Failures = [Failure() with { Position = seconds }] });

        Assert.Contains(expected + " before", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATitleTheUserCantSee_IsntNamed()
    {
        Create(_alice.Id).Report(Report("notRetried") with { ItemId = Guid.NewGuid() });

        var problem = Assert.Single(_store.GetAll());
        Assert.Equal((Guid.Empty, "Unknown title"), (problem.ItemId, problem.Title));
    }

    [Fact]
    public void AnotherUsersReport_IsntOverwritten()
    {
        var bob = TestData.User("bob");
        _users.GetUserById(bob.Id).Returns(bob);
        var id = Guid.NewGuid();
        Create(_alice.Id).Report(Report("notRetried", id));
        Create(bob.Id).Report(Report("recovered", id));

        Assert.Equal(["bob", "alice"], _store.GetAll().Select(p => p.User));
    }

    [Fact]
    public void UnknownReports_AreRefused()
    {
        Assert.IsType<UnauthorizedResult>(Create(Guid.NewGuid()).Report(Report("notRetried")));
        var controller = Create(_alice.Id);
        Assert.IsType<BadRequestResult>(controller.Report(null));
        Assert.IsType<BadRequestResult>(controller.Report(Report("nonsense")));
        Assert.IsType<BadRequestResult>(controller.Report(Report("notRetried", Guid.Empty)));
        Assert.IsType<BadRequestResult>(controller.Report(Report("notRetried") with { Failures = [] }));
        Assert.IsType<BadRequestResult>(controller.Report(Report("notRetried") with { Failures = [Failure() with { Kind = "nonsense" }] }));
        Assert.Empty(_store.GetAll());
    }

    [Fact]
    public void AFloodOfReports_IsCutOff()
    {
        var controller = Create(_alice.Id);
        for (var i = 0; i < PlaybackProblemLimiter.MaxPerWindow; i++)
        {
            Assert.IsType<NoContentResult>(controller.Report(Report("notRetried")));
        }

        Assert.Equal(429, Assert.IsType<StatusCodeResult>(controller.Report(Report("notRetried"))).StatusCode);
    }

    [Fact]
    public async Task AReport_IsPutBesideWhatTheServerWasTold_AtTheServersTime()
    {
        var consumer = new PlaybackEventsConsumer(_events);
        await consumer.OnEvent(Args<PlaybackStartEventArgs>(Guid.NewGuid(), Device, null));
        _time.Advance(TimeSpan.FromMinutes(40));
        await consumer.OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, Device, Session));
        await consumer.OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, "another-device", Session));
        _time.Advance(TimeSpan.FromSeconds(5));
        await consumer.OnEvent(Args<PlaybackStopEventArgs>(_movie.Id, Device, Session));
        _time.Advance(TimeSpan.FromSeconds(2));

        Create(_alice.Id).Report(Report("gaveUp") with
        {
            Ago = 2.5,
            Shown = "PlaybackError.PLAYER_ERROR",
            Failures = [Failure() with { Kind = "player", Code = "PLAYER_ERROR", Session = Session }],
            Steps = [new("play", -6), new("back", -0.2), new("problem", 0), new("error", 0)],
        });

        var problem = Assert.Single(_store.GetAll());
        var failed = _time.GetUtcNow() - TimeSpan.FromSeconds(2.5);
        Assert.Equal((failed, "PlaybackError.PLAYER_ERROR", "01234567"), (problem.At, problem.Shown, problem.Failures[0].Session));
        Assert.Equal(
            [
                new("play", failed - TimeSpan.FromSeconds(6)),
                new("serverStarted", failed - TimeSpan.FromSeconds(4.5), "01234567"),
                new("back", failed - TimeSpan.FromSeconds(0.2)),
                new("problem", failed),
                new("error", failed),
                new("serverStopped", failed + TimeSpan.FromSeconds(0.5), "01234567"),
            ],
            problem.Timeline!.Select(m => (m.What, m.At, m.Session)).Select(m => new Moment(m.What, m.At, m.Session)));
        Assert.EndsWith(
            "(PLAYER_ERROR) at 0:00 before the first frame. Jellyfin showed PlaybackError.PLAYER_ERROR. DirectPlay / mkv / hevc 10-bit HDR10 3840x2160 / eac3 6 ch. "
            + "Session 01234567. Before it: Play pressed (6.0 s), Back pressed (0.2 s). Result: playback ended.",
            Assert.Single(_log.Entries).Message,
            StringComparison.Ordinal);
        Assert.Equal(problem.Timeline!, Assert.Single(NewStore().GetAll()).Timeline!);
    }

    [Fact]
    public async Task WithoutSteps_TheTitlesStartAndTheLastMinuteAreListed_AndAnotherTitleSaysSo()
    {
        var consumer = new PlaybackEventsConsumer(_events);
        await consumer.OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, Device, null));
        await consumer.OnEvent(Args<PlaybackStopEventArgs>(_movie.Id, Device, null));
        await consumer.OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, Device, Session));
        _time.Advance(TimeSpan.FromMinutes(2));
        await consumer.OnEvent(Args<PlaybackStopEventArgs>(Guid.NewGuid(), Device, null));
        Create(_alice.Id).Report(Report("notRetried"));

        Assert.Equal(
            [("serverStarted", false, "01234567"), ("serverStopped", true, null)],
            Assert.Single(_store.GetAll()).Timeline!.Select(m => (m.What, m.OtherTitle, m.Session)));

        // One that has ended isn't the one that failed.
        await consumer.OnEvent(Args<PlaybackStopEventArgs>(_movie.Id, Device, Session));
        _time.Advance(TimeSpan.FromMinutes(5));
        Create(_alice.Id).Report(Report("notRetried"));
        Assert.Empty(_store.GetAll()[0].Timeline!);

        // Nor is a start of nothing known the start of a report that names nothing.
        await consumer.OnEvent(Args<PlaybackStartEventArgs>(Guid.Empty, Device, null));
        _time.Advance(TimeSpan.FromMinutes(5));
        Create(_alice.Id).Report(Report("gaveUp") with { ItemId = Guid.Empty, Shown = "ErrorDefault" });
        Assert.Empty(_store.GetAll()[0].Timeline!);

        // Whether it's another title can't be said of a report that has none.
        await consumer.OnEvent(Args<PlaybackStopEventArgs>(Guid.NewGuid(), Device, null));
        Create(_alice.Id).Report(Report("gaveUp") with { ItemId = Guid.Empty, Shown = "ErrorDefault" });
        Assert.False(Assert.Single(_store.GetAll()[0].Timeline!).OtherTitle);
    }

    [Fact]
    public async Task TheStart_IsListed_ThoughTheDevicesStepsBeginAfterIt()
    {
        await new PlaybackEventsConsumer(_events).OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, Device, null));
        _time.Advance(TimeSpan.FromSeconds(4));
        Create(_alice.Id).Report(Report("gaveUp") with { Steps = [new("problem", 0), new("error", 0)] });

        Assert.Equal(["serverStarted", "problem", "error"], Assert.Single(_store.GetAll()).Timeline!.Select(m => m.What));
    }

    [Fact]
    public void WhatADeviceSaysOfItsErrorAndSteps_IsOnlyNamesFromTheList()
    {
        Create(_alice.Id).Report(Report("gaveUp") with
        {
            Ago = 1e9,
            Shown = "http://nas/secret",
            Failures = [Failure() with { Session = "secret-secret-secret" }],
            Steps = [new("http://nas/secret", 0), new("play", -1e300), null!, new("problem", 1e300)],
        });

        var problem = Assert.Single(_store.GetAll());
        Assert.Equal(("unknown", null), (problem.Shown, problem.Failures[0].Session));
        Assert.Equal(TestData.Now - TimeSpan.FromDays(1), problem.At);
        Assert.Equal(["play", "problem"], problem.Timeline!.Select(m => m.What));
        Assert.DoesNotContain("secret", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APlaybackThatFailsAgainMuchLater_KeepsItsTimes_AndTheLogSaysWhatCameBeforeTheLastFailure()
    {
        Create(_alice.Id).Report(Report("gaveUp") with
        {
            Ago = 1801,
            Steps = [new("play", -3), new("problem", 0), new("retried", 0.5), new("next", 1799), new("problem", 1800)],
        });

        var problem = Assert.Single(_store.GetAll());
        Assert.Equal(TestData.Now - TimeSpan.FromSeconds(1801), problem.At);
        Assert.Equal(TestData.Now - TimeSpan.FromSeconds(1), problem.Timeline![^1].At);
        Assert.Contains("Next pressed (1.0 s). Result", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASong_IsntAPlaybackProblem()
    {
        var song = new MediaBrowser.Controller.Entities.Audio.Audio { Id = Guid.NewGuid(), Name = "Song" };
        _library.GetItemById<BaseItem>(song.Id, _alice).Returns(song);

        Assert.IsType<NoContentResult>(Create(_alice.Id).Report(Report("gaveUp") with { ItemId = song.Id, Shown = "ErrorDefault" }));
        Assert.Empty(_store.GetAll());
    }

    [Fact]
    public void AStartRefusedBeforeAnythingNamedIt_IsListedWithoutATitle()
    {
        _library.GetItemById<BaseItem>(Guid.Empty, _alice).Returns(_ => throw new ArgumentException("Guid can't be empty"));
        Create(_alice.Id).Report(Report("gaveUp") with { ItemId = Guid.Empty, Shown = "ErrorDefault" });

        Assert.Equal("Unknown title", Assert.Single(_store.GetAll()).Title);
    }

    [Fact]
    public void AnErrorWindowThatCameLater_IsLoggedToo()
    {
        var id = Guid.NewGuid();
        Create(_alice.Id).Report(Report("gaveUp", id));
        Create(_alice.Id).Report(Report("gaveUp", id) with { Shown = "ErrorDefault" });
        Create(_alice.Id).Report(Report("gaveUp", id) with { Shown = "ErrorDefault" });

        Assert.Equal(2, _log.Entries.Count);
        Assert.Contains("Jellyfin showed ErrorDefault", _log.Entries[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheServersEvents_AreKeptForTheNewestFew()
    {
        var consumer = new PlaybackEventsConsumer(_events);
        for (var i = 0; i < PlaybackEvents.PerDevice + 3; i++)
        {
            await consumer.OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, Device, null));
        }

        Assert.Equal(PlaybackEvents.PerDevice, _events.Of(_alice.Id, Device).Count);
        for (var i = 0; i < PlaybackEvents.MaxDevices; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await consumer.OnEvent(Args<PlaybackStartEventArgs>(_movie.Id, $"device {i}", null));
        }

        Assert.Empty(_events.Of(_alice.Id, Device));
        Assert.Single(_events.Of(_alice.Id, "device 0"));
        Assert.Empty(_events.Of(_alice.Id, null));
    }

    [Fact]
    public void Problems_OutlastARestart_TheNewestKept_AndCanBeCleared()
    {
        for (var i = 0; i < PlaybackProblemStore.Capacity + 5; i++)
        {
            _store.Save(new PlaybackProblem(Guid.NewGuid(), _alice.Id, "alice", _movie.Id, $"Title {i}", "Chrome", _time.GetUtcNow(), "notRetried", null, [Failure()]));
        }

        var again = NewStore();
        Assert.Equal(PlaybackProblemStore.Capacity, again.GetAll().Count);
        Assert.Equal(_store.GetAll()[0].Failures, again.GetAll()[0].Failures);
        Assert.Equal($"Title {PlaybackProblemStore.Capacity + 4}", again.GetAll()[0].Title);

        again.Clear();
        Assert.Empty(NewStore().GetAll());
    }

    [Fact]
    public void Clear_FailsWhenTheListWouldComeBack_AndTheLogDoesntNameTheFolder()
    {
        Create(_alice.Id).Report(Report("notRetried"));

        // A folder where the temporary file goes: writing fails for any user, root included.
        Directory.CreateDirectory(Path.Combine(_dir, "playback-problems.json.tmp"));

        Assert.Equal(500, Assert.IsType<StatusCodeResult>(Create(_alice.Id).Clear()).StatusCode);
        Assert.Single(_store.GetAll());
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains(_dir, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""[null, {"User":"a"}, {"User":"a","Title":"b","Device":"c","Outcome":"later","Failures":[{"Kind":"decoder"}]}]""")]
    public void ABrokenFile_IsStartedOver(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "playback-problems.json"), content);

        Assert.Empty(NewStore().GetAll());
    }

    private static PlaybackFailure Failure() =>
        new("decoder", "PIPELINE_ERROR_DECODE", 0, true, 1, "DirectPlay", "mkv", "hevc 10-bit HDR10 3840x2160", "eac3 6 ch", "off", null, null, true, true);

    private T Args<T>(Guid itemId, string device, string? session)
        where T : PlaybackProgressEventArgs, new() =>
        new() { Users = [_alice], DeviceId = device, Item = new Movie { Id = itemId }, PlaySessionId = session };

    private PlaybackProblemStore NewStore() => new(Path.Combine(_dir, "playback-problems.json"), _log);

    private PlaybackReportDto Report(string outcome, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), _movie.Id, "Chrome 143, Windows", outcome, null, [Failure()]);

    private PlaybackProblemsController Create(Guid userId)
    {
        return new PlaybackProblemsController(_store, _limiter, _events, _users, _library, _time, NullLogger<PlaybackProblemsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimsPrincipalExtensions.UserIdClaim, userId.ToString("N")), new Claim(ClaimsPrincipalExtensions.DeviceIdClaim, Device)], "test")),
                },
            },
        };
    }

    private sealed record Moment(string What, DateTimeOffset At, string? Session = null);
}
