using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Optimize;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public sealed partial class OptimizeCompareTests : IDisposable
{
    private readonly OptimizeHarness _h = new();
    private readonly ClipTools _tools = new();
    private readonly OptimizeCompare _compare;
    private readonly string _cache;

    public OptimizeCompareTests()
    {
        _cache = Path.Combine(_h.Library.Base, "cache");
        _compare = Compare(_tools);
    }

    private string Clips => Path.Combine(_cache, "lumen-compare");

    public void Dispose()
    {
        _tools.Finish.TrySetResult();
        _compare.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task AKeptOriginal_IsComparedWithItsOptimizedFile()
    {
        var record = Optimized();

        var (found, problem, pair) = await _compare.LookAsync(record.Id, CancellationToken.None);

        Assert.True(found);
        Assert.Null(problem);
        Assert.Equal(new OptimizeCompareDto("job1", "Heat (1995)", 120, 20, 1000, 400, "h264", "hevc", 1920, 1080, false), pair);
        Assert.Equal([record.Final, record.Original!], _tools.Probed);
    }

    [Fact]
    public async Task ACopyInAnotherFolder_IsComparedWithTheLibrarysOwnFile()
    {
        var source = _h.Library.Film();
        var plan = _h.Library.Plan(source, 400, _h.Library.InFolder);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var title = Guid.NewGuid();
        _h.Host.Titles[title] = source;
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Done) with { Original = null });

        Assert.NotNull((await _compare.LookAsync("job1", CancellationToken.None)).Pair);
        Assert.Equal([plan.Final, source], _tools.Probed);
        Assert.Equal("job1", _compare.ResultOf(title));
    }

    [Theory]
    [InlineData("deleted", "The original isn't kept any more, so there's nothing to compare.")]
    [InlineData("undone", "The original isn't kept any more, so there's nothing to compare.")]
    [InlineData("offline", "Lumen can't find the original at ")]
    [InlineData("changed", "The original has changed since it was optimized, so the two can't be compared.")]
    [InlineData("replaced", "The optimized file has been replaced or changed since, so the two can't be compared.")]
    [InlineData("gone", "Lumen can't find the optimized file at ")]
    [InlineData("unreadable", "Jellyfin's ffprobe couldn't read Heat (1995).mkv.")]
    public async Task WithoutBothFilesAsTheyWere_NothingIsShown(string what, string why)
    {
        var record = Optimized();
        switch (what)
        {
            case "deleted":
                _h.Journal.Save(record with { OriginalDeletedAt = TestData.Now });
                break;
            case "undone":
                _h.Journal.Save(record with { State = OptimizeState.Undone });
                break;
            case "offline":
                File.Delete(record.Original!);
                break;
            case "changed":
                // The same size: only its contents tell.
                TempLibrary.Write(record.Original!, 1000, (byte)'X');
                break;
            case "replaced":
                TempLibrary.Write(record.Final, 400, (byte)'X');
                break;
            case "gone":
                File.Delete(record.Final);
                break;
            default:
                _tools.Json = null;
                break;
        }

        var (found, problem, pair) = await _compare.LookAsync(record.Id, CancellationToken.None);
        var clip = await _compare.ClipAsync(record.Id, 0, false, CancellationToken.None);

        Assert.True(found);
        Assert.Null(pair);
        Assert.StartsWith(why, problem, StringComparison.Ordinal);
        Assert.Equal(problem, clip.Problem);
        Assert.Empty(_tools.Made);
    }

    [Fact]
    public async Task AnUnknownResult_IsNotFound()
    {
        Assert.False((await _compare.LookAsync("nope", CancellationToken.None)).Found);
        Assert.False((await _compare.ClipAsync("nope", 0, false, CancellationToken.None)).Found);
    }

    [Fact]
    public void ATitle_IsFoundByWhereItsFileIs_WhileItsOriginalIsKept()
    {
        var record = Optimized();
        var (title, other) = (Guid.NewGuid(), Guid.NewGuid());
        _h.Host.Titles[title] = record.Final;
        _h.Host.Titles[other] = _h.Library.Film(name: "Ronin (1998)");

        Assert.Equal(record.Id, _compare.ResultOf(title));
        Assert.Null(_compare.ResultOf(other));
        Assert.Null(_compare.ResultOf(record.ItemId));

        // Optimized again after an upgrade: the newest one with its original.
        _h.Journal.Save(record with { Id = "job2" });
        Assert.Equal("job2", _compare.ResultOf(title));

        _h.Journal.Save(record with { Id = "job2", OriginalDeletedAt = TestData.Now });
        _h.Journal.Save(record with { OriginalDeletedAt = TestData.Now });
        Assert.Null(_compare.ResultOf(title));
    }

    [Fact]
    public async Task AClip_IsSentOnce_AndLeavesNothingBehind()
    {
        var record = Optimized();
        var left = Path.Combine(Clips, "lumen-clip-" + Guid.NewGuid().ToString("N") + ".mp4");
        TempLibrary.Write(left, 10);

        var clip = await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);

        Assert.NotNull(clip.Clip);
        Assert.Equal(ClipTools.Size, clip.Clip.Length);
        Assert.False(File.Exists(left));
        Assert.Single(Directory.GetFiles(Clips));

        await clip.Clip.DisposeAsync();
        Assert.Empty(Directory.GetFiles(Clips));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(record.Final));
    }

    [Fact]
    public async Task OnlyLumensOwnClips_AreClearedAway()
    {
        var record = Optimized();
        string[] theirs = ["0123456789abcdef0123456789abcdef.mp4", "Heat (1995).mp4", "lumen-clip-1.mp4"];
        foreach (var name in theirs)
        {
            TempLibrary.Write(Path.Combine(Clips, name), 10);
        }

        await (await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip!.DisposeAsync();

        Assert.Equal(theirs, Directory.GetFiles(Clips).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NothingIsClearedAway_ThroughALink()
    {
        var record = Optimized();
        var elsewhere = Path.Combine(_h.Library.Base, "elsewhere");
        var theirs = Path.Combine(elsewhere, "lumen-clip-" + Guid.NewGuid().ToString("N") + ".mp4");
        TempLibrary.Write(theirs, 10);
        Directory.CreateDirectory(_cache);
        try
        {
            Directory.CreateSymbolicLink(Clips, elsewhere);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // Windows lets only an administrator make one.
            return;
        }

        await (await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip!.DisposeAsync();

        Assert.Equal(theirs, Assert.Single(Directory.GetFiles(elsewhere)));
    }

    [Theory]
    [InlineData("undone", "The original isn't kept any more, so there's nothing to compare.")]
    [InlineData("moved", "The files changed while the clip was made. Try again.")]
    [InlineData("swapped", "The optimized file has been replaced or changed since, so the two can't be compared.")]
    public async Task FilesThatChangeWhileTheyreRead_AreNotShown(string what, string why)
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        var asked = _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);
        await Until(() => _tools.Made.Count == 1);

        switch (what)
        {
            case "undone":
                _h.Journal.Save(record with { State = OptimizeState.Undone });
                break;
            case "moved":
                var moved = Path.Combine(_h.Library.Base, "moved.mkv");
                File.Copy(record.Original!, moved);
                _h.Journal.Save(record with { Original = moved });
                break;
            default:
                // As an Undo half-way through has it: the original back in its place.
                File.Copy(record.Original!, record.Final, true);
                break;
        }

        _tools.Finish.SetResult();
        var clip = await asked;

        Assert.Null(clip.Clip);
        Assert.Equal(why, clip.Problem);
        Assert.Empty(Directory.GetFiles(Clips));
    }

    [Fact]
    public async Task AClipThatTakesAWhile_IsAskedForAgain_AndMadeOnce()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(200);

        CompareClip clip;
        do
        {
            clip = await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);
            Assert.Null(clip.Clip);
            Assert.Null(clip.Problem);
        }
        while (clip.Percent == 0);

        Assert.Equal(50, clip.Percent);
        _tools.Finish.SetResult();
        clip = await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);

        Assert.NotNull(clip.Clip);
        await clip.Clip.DisposeAsync();
        Assert.Single(_tools.Made);
    }

    [Fact]
    public async Task AnotherPiece_TakesTheOnesPlace_ThatNobodyWaitsForAnyMore()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(200);
        _compare.Grace = TimeSpan.Zero;
        Assert.Null((await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip);

        var second = _compare.ClipAsync(record.Id, 60, false, CancellationToken.None);
        await Until(() => _tools.Stopped == 1);
        _tools.Finish.SetResult();
        var clip = await second;
        while (clip.Clip is null)
        {
            clip = await _compare.ClipAsync(record.Id, 60, false, CancellationToken.None);
        }

        await clip.Clip.DisposeAsync();
        Assert.Equal(["30", "60"], _tools.Made.Select(From));
        Assert.Equal(1, _tools.MostAtOnce);
        Assert.Empty(Directory.GetFiles(Clips));
    }

    [Fact]
    public async Task APieceSomeoneElseWaitsFor_IsFinishedFirst()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        var first = _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);
        await Until(() => _tools.Made.Count == 1);
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(100);

        var second = await _compare.ClipAsync(record.Id, 60, false, CancellationToken.None);
        Assert.Equal((null, null, 0), (second.Clip, second.Problem, second.Percent));
        _tools.Finish.SetResult();
        var clip = await first;

        Assert.NotNull(clip.Clip);
        await clip.Clip.DisposeAsync();
        Assert.Equal(0, _tools.Stopped);
        Assert.Single(_tools.Made);
    }

    [Fact]
    public async Task APieceSomeoneElseIsAboutToAskForAgain_IsLeftToThem()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(200);
        _compare.Grace = TimeSpan.FromMinutes(1);
        Assert.Null((await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip);

        Assert.Null((await _compare.ClipAsync(record.Id, 60, false, CancellationToken.None)).Clip);
        _tools.Finish.SetResult();
        var clip = await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);

        await clip.Clip!.DisposeAsync();
        Assert.Equal("30", From(Assert.Single(_tools.Made)));
    }

    [Fact]
    public async Task APieceNobodyWants_DoesntStayInTheWay_HoweverManyWaitForAnother()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(200);
        _compare.Grace = TimeSpan.FromMilliseconds(300);
        Assert.Null((await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip);
        _tools.Finish.SetResult();

        // Two pages, each always waiting as the other asks again.
        var got = await Task.WhenAll(Ask(60, 0), Ask(90, 100));

        Assert.All(got, Assert.True);
        Assert.Equal(["30", "60", "90"], _tools.Made.Select(From).Order());
        Assert.Equal(1, _tools.MostAtOnce);

        async Task<bool> Ask(int at, int after)
        {
            await Task.Delay(after);
            for (var i = 0; i < 100; i++)
            {
                if ((await _compare.ClipAsync(record.Id, at, false, CancellationToken.None)).Clip is { } clip)
                {
                    await clip.DisposeAsync();
                    return true;
                }
            }

            return false;
        }
    }

    [Fact]
    public async Task ThePieceAfterOneGivenUp_WaitsForItsFfmpegToEnd()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        _tools.Ending = new TaskCompletionSource();
        using var page = new CancellationTokenSource();
        var first = _compare.ClipAsync(record.Id, 30, false, page.Token);
        await Until(() => _tools.Made.Count == 1);
        await page.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        _tools.Finish = _tools.Ending;

        var second = _compare.ClipAsync(record.Id, 60, false, CancellationToken.None);
        await Task.Delay(200);
        Assert.Single(_tools.Made);
        _tools.Ending.SetResult();

        await (await second).Clip!.DisposeAsync();
        Assert.Equal(1, _tools.MostAtOnce);
    }

    [Fact]
    public async Task OnceJellyfinStops_NothingIsStartedAgain()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        var asked = _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);
        await Until(() => _tools.Made.Count == 1);

        _compare.Dispose();

        Assert.Equal("Jellyfin is stopping.", (await asked).Problem);
        Assert.Equal("Jellyfin is stopping.", (await _compare.ClipAsync(record.Id, 60, false, CancellationToken.None)).Problem);
        Assert.Single(_tools.Made);
        Assert.Empty(Directory.GetFiles(Clips));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APageThatIsClosed_StopsItsClip(bool saysSo)
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        using var page = new CancellationTokenSource();
        if (saysSo)
        {
            var asked = _compare.ClipAsync(record.Id, 30, false, page.Token);
            await Until(() => _tools.Made.Count == 1);
            await page.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        }
        else
        {
            // Its last request was answered "not yet", and it never asked again.
            _compare.AnswerWithin = TimeSpan.FromMilliseconds(200);
            _compare.KeptFor = TimeSpan.FromMilliseconds(100);
            Assert.Null((await _compare.ClipAsync(record.Id, 30, false, page.Token)).Clip);
        }

        await Until(() => _tools.Stopped == 1);
        await Until(() => Directory.GetFiles(Clips).Length == 0);
    }

    [Fact]
    public async Task AClipNobodyFetches_IsDeleted()
    {
        var record = Optimized();
        _tools.Finish = new TaskCompletionSource();
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(200);
        _compare.KeptFor = TimeSpan.FromMilliseconds(400);
        Assert.Null((await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip);
        _tools.Finish.SetResult();
        await Until(() => Directory.GetFiles(Clips).Length == 1);

        await Until(() => Directory.GetFiles(Clips).Length == 0);
    }

    [Fact]
    public async Task AClipFfmpegCantMake_SaysWhy_AndCanBeAskedForAgain()
    {
        var record = Optimized();
        _tools.Fails = "Error while decoding stream #0:0";

        var clip = await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);

        Assert.Equal("Jellyfin's FFmpeg couldn't make the clip: Error while decoding stream #0:0 Try another moment.", clip.Problem);
        Assert.Empty(Directory.GetFiles(Clips));

        _tools.Fails = null;
        clip = await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None);
        Assert.NotNull(clip.Clip);
        await clip.Clip.DisposeAsync();
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(30, 30)]
    [InlineData(int.MaxValue, 100)]
    public async Task AMomentOutsideTheFilm_IsBroughtInside(int asked, int from)
    {
        var record = Optimized();

        var clip = await _compare.ClipAsync(record.Id, asked, false, CancellationToken.None);

        await clip.Clip!.DisposeAsync();
        var args = Assert.Single(_tools.Made);
        Assert.Equal(from.ToString(CultureInfo.InvariantCulture), From(args));
        Assert.Equal([record.Original!, record.Final], args.Where((_, i) => i > 0 && args[i - 1] == "-i"));
    }

    [Fact]
    public async Task OnlyAPictureTooLargeToShowWhole_IsShownByItsMiddle()
    {
        var record = Optimized();
        await (await _compare.ClipAsync(record.Id, 30, true, CancellationToken.None)).Clip!.DisposeAsync();
        _tools.Json = FakeTools.Json("hevc", width: 3840, height: 1600);
        await (await _compare.ClipAsync(record.Id, 30, true, CancellationToken.None)).Clip!.DisposeAsync();
        await (await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip!.DisposeAsync();

        Assert.True((await _compare.LookAsync(record.Id, CancellationToken.None)).Pair!.Detail);
        Assert.Equal([false, true, false], _tools.Made.Select(args => args[args.IndexOf("-filter_complex") + 1].Contains("crop=", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("10.010\n10.052\n10.094\n", 10, 10.031)]
    [InlineData("9.96,\n10.094,\n10.010,\n10.052,\n", 10, 10.031)]
    [InlineData("N/A\nN/A\n", 10, 10)]
    [InlineData("10.010\n", 10, 10)]
    [InlineData("", 10, 10)]
    public void AClip_StartsBetweenTwoFrames(string times, double from, double start) =>
        Assert.Equal(start, OptimizeCompare.BetweenFrames(times, from), 6);

    [Theory]
    [InlineData("mpegts", "data", 2.3)]
    [InlineData("mpegts", "audio", 1.4)]
    [InlineData("matroska,webm", "data", 1.4)]
    public async Task ARecordingWhoseFirstStreamIsLeftOut_IsReadLater_AsItsEncodeCountsFromTheNext(string format, string first, double encodedFrom)
    {
        var record = Optimized();
        _tools.Json = $$"""
            {"streams":[
              {"codec_type":"{{first}}","codec_name":"bin_data","start_time":"1.400000"},
              {"codec_type":"audio","codec_name":"ac3","start_time":"2.300000"},
              {"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"avg_frame_rate":"25/1","start_time":"2.340000"}],
             "format":{"format_name":"{{format}}","start_time":"1.400000","duration":"120.0"} }
            """;

        await (await _compare.ClipAsync(record.Id, 30, false, CancellationToken.None)).Clip!.DisposeAsync();

        var args = Assert.Single(_tools.Made);
        var starts = Start().Matches(args[args.IndexOf("-filter_complex") + 1]).Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        Assert.Equal([30 + encodedFrom, 30], starts);

        // FFmpeg counts the place it's told to look for from the start of the file.
        Assert.Equal(30 + encodedFrom - 1.4, double.Parse(args[args.IndexOf("-ss") + 1], CultureInfo.InvariantCulture), 6);
    }

    [Fact]
    public async Task ThePage_IsToldApart_NotYet_Refused_AndUnknown()
    {
        var record = Optimized();
        var controller = new OptimizeController(_h.Storage, _h.ConfigStore, _h.Service, _h.Journal, Substitute.For<ITaskManager>(), _compare)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        _tools.Finish = new TaskCompletionSource();
        _compare.AnswerWithin = TimeSpan.FromMilliseconds(50);

        Assert.IsType<OptimizeClipDto>(Assert.IsType<AcceptedResult>(await controller.CompareClip(record.Id, 30, false, CancellationToken.None)).Value);
        _tools.Finish.SetResult();
        _compare.AnswerWithin = TimeSpan.FromSeconds(30);
        var video = Assert.IsType<FileStreamResult>(await controller.CompareClip(record.Id, 30, false, CancellationToken.None));
        await video.FileStream.DisposeAsync();
        Assert.Equal("video/mp4", video.ContentType);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl);
        Assert.Equal(record.Id, (await controller.Compare(record.Id, CancellationToken.None)).Value!.Id);

        Assert.IsType<NotFoundResult>(await controller.CompareClip("nope", 30, false, CancellationToken.None));
        Assert.IsType<NotFoundResult>((await controller.Compare("nope", CancellationToken.None)).Result);
        File.Delete(record.Original!);
        Assert.IsType<ConflictObjectResult>(await controller.CompareClip(record.Id, 30, false, CancellationToken.None));
        Assert.IsType<ConflictObjectResult>((await controller.Compare(record.Id, CancellationToken.None)).Result);

        var title = Guid.NewGuid();
        _h.Host.Titles[title] = record.Final;
        Assert.Equal(record.Id, controller.Comparable(title).Value!.Id);
        Assert.Null(controller.Comparable(Guid.NewGuid()).Value!.Id);
    }

    [Theory]
    [InlineData("recording.ts", 0)]
    [InlineData("recording.ts", 3)]
    [InlineData("recording.ts", 14)]
    [InlineData("divx.avi", 0)]
    [InlineData("divx.avi", 14)]
    [InlineData("film.mkv", 0)]
    [InlineData("film.mkv", 14)]
    [InlineData("varied.mkv", 14)]
    public async Task WithARealFfmpeg_BothHalvesShowTheSameFrame_ThoughTheContainersTimeThemDifferently(string kind, int at)
    {
        var tools = new OptimizeTools();
        if (await OptimizeFfmpegTests.FindAsync(tools) is not var (ffmpeg, ffprobe))
        {
            return;
        }

        // An MPEG-TS starts at a time of its own, counts in 90,000ths and has its picture start after its sound; an AVI
        // may have frames without a time; the optimized MKV counts in thousandths. The varied film has four times the
        // frames for a while, and its optimized file lacks one of them.
        var source = Path.Combine(_h.Library.Root, "Test (2026)", "Test (2026)" + Path.GetExtension(kind));
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        string[] codec = kind == "divx.avi"
            ? ["-c:v", "mpeg4", "-q:v", "2", "-bf", "2", "-c:a", "mp2"]
            : ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-bf", "2", "-c:a", "mp2"];
        var varied = kind == "varied.mkv";
        string[] frames = varied ? ["-vf", "select='between(t,16,22)+not(mod(n,4))'", "-fps_mode", "passthrough"] : [];
        await Run(ffmpeg, ["-itsoffset", kind == "recording.ts" ? "0.7" : "0", "-f", "lavfi", "-i", "testsrc2=s=320x240:r=24000/1001:d=36", "-f", "lavfi", "-i", "sine=d=36", .. frames, .. codec, "-g", "50", "-pix_fmt", "yuv420p", source]);
        var plan = _h.Library.Plan(source, null);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Work)!);
        await Run(ffmpeg, ["-fflags", "+genpts", "-i", source, "-map", "0", .. varied ? ["-vf", "select='not(eq(n,150))'"] : Array.Empty<string>(), "-c:a", "copy", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "20", "-fps_mode", "passthrough", "-enc_time_base:v", "demux", plan.Work]);
        var (was, now) = (new FileInfo(source).Length, new FileInfo(plan.Work).Length);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, now).Placed);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Done, was, now));
        _h.Host.FfmpegPath = ffmpeg;
        _h.Host.FfprobePath = ffprobe;
        using var compare = Compare(tools);
        compare.AnswerWithin = TimeSpan.FromMinutes(1);

        var clip = await compare.ClipAsync("job1", at, false, CancellationToken.None);

        Assert.Null(clip.Problem);
        var made = Path.Combine(_h.Library.Base, "clip.mp4");
        await using (var copy = File.Create(made))
        {
            await clip.Clip!.CopyToAsync(copy);
        }

        await clip.Clip!.DisposeAsync();
        var facts = OptimizeProbe.Parse((await tools.RunAsync(ffprobe, OptimizeCommand.Probe(made), null, TimeSpan.FromMinutes(1), CancellationToken.None)).Output)!;
        Assert.Equal((320, 480), (facts.Width, facts.Height));
        Assert.InRange(facts.VideoSeconds!.Value, 19.5, 20.05);
        Assert.InRange(facts.VideoFrames!.Value, varied ? 220 : 477, varied ? 235 : 481);

        var (same, next) = (await Alike(0), await Alike(1));
        var before = await Alike(1, "[b]", "[a]");
        Assert.True(same > next + 0.02 && same > before + 0.02, $"The halves are {same} alike, {next} one frame on, and {before} one frame back.");

        async Task<double> Alike(int later, string first = "[a]", string second = "[b]")
        {
            var result = await tools.RunAsync(
                ffmpeg,
                [
                    "-hide_banner", "-nostdin", "-i", made, "-lavfi",
                    $"split[x][y];[x]crop=iw:ih/2:0:0[a];[y]crop=iw:ih/2:0:ih/2[b];{first}settb=AVTB,setpts=N/(24*TB)[t];{second}trim=start_frame={later},settb=AVTB,setpts=N/(24*TB)[u];[t][u]ssim",
                    "-f", "null", "-",
                ],
                null,
                TimeSpan.FromMinutes(1),
                CancellationToken.None);
            return double.Parse(Ssim().Match(result.Errors).Groups[1].Value, CultureInfo.InvariantCulture);
        }

        async Task Run(string program, params string[] args)
        {
            var result = await tools.RunAsync(program, ["-hide_banner", "-nostdin", "-y", "-v", "error", .. args], null, TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.True(result.Ok, result.LastError);
        }
    }

    [Theory]
    [InlineData("3840x2160", "1", false, 1920, 2160)]
    [InlineData("3840x2160", "1", true, 1920, 2160)]
    [InlineData("2160x3840", "1", false, 608, 2160)]
    [InlineData("2880x2160", "1", false, 1440, 2160)]
    [InlineData("1440x1080", "4/3", false, 1920, 2160)]
    [InlineData("1918x802", "1", false, 1918, 1604)]
    public async Task WithARealFfmpeg_AHalfIsNoLargerThan1080p_InTheFilmsShape(string size, string pixel, bool detail, int width, int height)
    {
        var tools = new OptimizeTools();
        if (await OptimizeFfmpegTests.FindAsync(tools) is not var (ffmpeg, ffprobe))
        {
            return;
        }

        var film = Path.Combine(_h.Library.Base, "film.mkv");
        var made = Path.Combine(_h.Library.Base, "clip.mp4");
        await Run(ffmpeg, ["-hide_banner", "-nostdin", "-v", "error", "-f", "lavfi", "-i", $"testsrc2=s={size}:r=5:d=1,setsar={pixel}", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", film]);

        await Run(ffmpeg, OptimizeCompare.Build(new(film, 0, 0, 0), new(film, 0, 0, 0), detail, 0, made));

        var facts = OptimizeProbe.Parse((await Run(ffprobe, OptimizeCommand.Probe(made))).Output)!;
        Assert.Equal((width, height), (facts.Width, facts.Height));

        async Task<ToolResult> Run(string program, IReadOnlyList<string> args)
        {
            var result = await tools.RunAsync(program, args, null, TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.True(result.Ok, result.LastError);
            return result;
        }
    }

    [GeneratedRegex(@"All:([0-9.]+)")]
    private static partial Regex Ssim();

    [GeneratedRegex(@"trim=start=([0-9.]+)")]
    private static partial Regex Start();

    /// <summary>Where a clip was read from: the same moment of both files.</summary>
    private static string From(List<string> args)
    {
        var starts = Start().Matches(args[args.IndexOf("-filter_complex") + 1]);
        Assert.Equal(2, starts.Count);
        Assert.Equal(starts[0].Groups[1].Value, starts[1].Groups[1].Value);
        return starts[0].Groups[1].Value;
    }

    private static async Task Until(Func<bool> so)
    {
        for (var i = 0; i < 500 && !so(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(so());
    }

    private OptimizeCompare Compare(IOptimizeTools tools)
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(_cache);
        return new OptimizeCompare(_h.Journal, _h.Host, tools, paths, TimeProvider.System, new ListLogger<OptimizeCompare>()) { AnswerWithin = TimeSpan.FromSeconds(30) };
    }

    /// <summary>A film optimized in its place, its original kept.</summary>
    private OptimizeRecord Optimized()
    {
        var source = _h.Library.Film();
        var plan = _h.Library.Plan(source, 400);
        var (was, now) = (OptimizeFiles.Print(source), OptimizeFiles.Print(plan.Work));
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var record = OptimizeFilesTests.Record(plan, OptimizeState.Done) with { SourcePrint = was, OptimizedPrint = now };
        _h.Journal.Save(record);
        return record;
    }

    /// <summary>Stands in for FFmpeg: says it's half-way, then writes a clip once the test lets it.</summary>
    private sealed class ClipTools : IOptimizeTools
    {
        public const int Size = 64;
        private readonly Lock _lock = new();
        private int _now;

        /// <summary>Gets or sets what ffprobe says of both files; null when it can't read them.</summary>
        public string? Json { get; set; } = string.Empty;

        public string? Fails { get; set; }

        public TaskCompletionSource Finish { get; set; } = Done();

        /// <summary>Gets or sets what a stopped FFmpeg takes to end.</summary>
        public TaskCompletionSource Ending { get; set; } = Done();

        public List<string> Probed { get; } = [];

        public List<List<string>> Made { get; } = [];

        public int Stopped { get; private set; }

        public int MostAtOnce { get; private set; }

        public async Task<ToolResult> RunAsync(string program, IReadOnlyList<string> arguments, Action<string>? onOutput, TimeSpan quietLimit, CancellationToken cancellationToken)
        {
            if (program == FakeTools.Ffprobe)
            {
                if (arguments.Contains("-read_intervals"))
                {
                    return new ToolResult(0, string.Empty, string.Empty, 0, false);
                }

                Probed.Add(arguments[^1]);
                return Json is null
                    ? new ToolResult(1, string.Empty, "Invalid data found when processing input", 1, false)
                    : new ToolResult(0, Json.Length > 0 ? Json : FakeTools.Json(TempLibrary.First(arguments[^1]) == (byte)'N' ? "hevc" : "h264"), string.Empty, 0, false);
            }

            lock (_lock)
            {
                Made.Add([.. arguments]);
                MostAtOnce = Math.Max(MostAtOnce, ++_now);
            }

            try
            {
                TempLibrary.Write(arguments[^1], Size);
                onOutput!("out_time_us=10000000");
                await Finish.Task.WaitAsync(cancellationToken);
                return Fails is null ? new ToolResult(0, string.Empty, string.Empty, 0, false) : new ToolResult(1, string.Empty, Fails, 1, false);
            }
            catch (OperationCanceledException)
            {
                lock (_lock)
                {
                    Stopped++;
                }

                await Ending.Task;
                throw;
            }
            finally
            {
                lock (_lock)
                {
                    _now--;
                }
            }
        }

        private static TaskCompletionSource Done()
        {
            var done = new TaskCompletionSource();
            done.SetResult();
            return done;
        }
    }
}
