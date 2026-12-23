using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public sealed class OptimizeServiceTests : IDisposable
{
    private readonly OptimizeHarness _h = new();
    private readonly Progress _progress = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task TurnedOff_ARunDoesNothingAtAll()
    {
        _h.Config = new PluginConfiguration();
        var film = _h.Film();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Calls);
        Assert.Empty(_h.Journal.All());
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.False(Directory.Exists(Path.Combine(_h.Library.Root, ".lumen")));
    }

    [Fact]
    public async Task ARun_OptimizesWhatIsSmaller_AndKeepsWhatIsNot()
    {
        var smaller = _h.Film("Heat (1995)");
        var larger = _h.Film("Ronin (1998)");
        var equal = _h.Film("Thief (1981)");
        _h.Tools.WorkSize = source => source == smaller.Path ? 400 : source == larger.Path ? 1400 : 1000;

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(smaller.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(larger.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(equal.Path!));
        var status = _h.Service.Status();
        Assert.False(status.Running);
        Assert.Equal("1 file optimized, 2 kept as they were (no saving).", status.Message);
        Assert.Equal(new OptimizeDoneDto(1, 600, 1, 1000, 0, 0, 1, 0, Retryable: 2), status.Totals with { OriginalsSet = string.Empty });
        Assert.NotEmpty(status.Totals.OriginalsSet);
        Assert.Equal(3, status.Recent.Count);
        var done = status.Recent.Single(r => r.State == "Done");
        Assert.True(done.CanUndo);
        Assert.True(done.OriginalKept);
        Assert.All(status.Recent.Where(r => r.State != "Done"), r => Assert.False(r.CanUndo || r.OriginalKept));
        Assert.Equal(100, _progress.Last);
    }

    [Fact]
    public async Task ASecondRun_DoesNotTryTheSameFilesAgain()
    {
        _h.Film("Heat (1995)");
        var larger = _h.Film("Ronin (1998)");
        _h.Tools.WorkSize = source => source == larger.Path ? 1400 : 400;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var encodes = _h.Tools.Encodes.Count;

        // Jellyfin's database still describes the original of the optimized film; the journal knows better.
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(2, encodes);
        Assert.Equal(encodes, _h.Tools.Encodes.Count);
    }

    [Fact]
    public async Task OriginalsAreKept_UntilTheDaysTheAdminChose()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var original = _h.Journal.All().Single().Original!;

        _h.Time.Advance(TimeSpan.FromDays(100));
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // Kept by default, however long ago.
        Assert.True(File.Exists(original));

        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeOriginalsDays = 200 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(original));

        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeOriginalsDays = 30 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.False(File.Exists(original));
        var record = _h.Journal.All().Single();
        Assert.NotNull(record.OriginalDeletedAt);
        Assert.False(record.OriginalKept);
        Assert.Equal(new OptimizeDoneDto(1, 600, 0, 0, 0, 0, 0, 0), _h.Service.Status().Totals);
    }

    [Fact]
    public async Task AnOriginalPastItsDays_IsStillKeptWhenItsOptimizedFileIsGone()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var original = _h.Journal.All().Single().Original!;
        File.Delete(film.Path!);
        _h.Scanner.Files.Clear();

        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeOriginalsDays = 30 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(original));
    }

    [Fact]
    public async Task ARun_FirstPutsRightASwapThatWasInterrupted()
    {
        var film = _h.Film();
        var plan = _h.Library.Plan(film.Path!, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(film.Path!, plan.Original!);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping));
        _h.Scanner.Files.Clear();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Failed, _h.Journal.All().Single().State);
        Assert.Contains(film.Path!, _h.Host.Changed);
    }

    [Fact]
    public async Task WithAnUnreadableJournal_NothingIsOptimized_AndThePageSaysWhy()
    {
        var film = _h.Film();
        _h.Journal.Unusable = true;

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Calls);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Contains("history", _h.Service.Status().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhileSomeoneIsWatching_NoEncodeStarts()
    {
        _h.Film();
        _h.Host.Playing = true;

        var run = _h.Service.RunAsync(_progress, CancellationToken.None);
        await Until(() => _h.Service.Status().Paused);

        Assert.Empty(_h.Tools.Encodes);
        Assert.True(_h.Service.Status().Running);

        _h.Host.Playing = false;
        await Until(() =>
        {
            _h.Time.Advance(TimeSpan.FromSeconds(30));
            return run.IsCompleted;
        });
        await run;

        Assert.Single(_h.Tools.Encodes);
        Assert.False(_h.Service.Status().Paused);
    }

    [Fact]
    public async Task Stopping_EndsTheRun_AndSaysTheFileWasLeftAlone()
    {
        var film = _h.Film();
        using var cancel = new CancellationTokenSource();
        _h.Tools.DuringEncode = cancel.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Service.RunAsync(_progress, cancel.Token));

        var status = _h.Service.Status();
        Assert.False(status.Running);
        Assert.Contains("Stopped", status.Message, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.True(Assert.Single(_h.Journal.All()).Retry);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_h.Library.Root, ".lumen", "work")));
    }

    // The encoder for a run.
    [Fact]
    public async Task Automatic_UsesTheGraphicsCardOnlyWhenATestEncodeWorks()
    {
        _h.Host.HardwareAcceleration = "nvenc";

        var works = await _h.Service.ChooseEncoderAsync(TempLibrary.InLibrary, CancellationToken.None);
        _h.Tools.HardwareTestPasses = false;
        var broken = await _h.Service.ChooseEncoderAsync(TempLibrary.InLibrary, CancellationToken.None);

        Assert.Equal(("hevc_nvenc", "libx265"), (works.Encoder!.Name, works.Fallback!.Name));
        Assert.Equal(("libx265", null), (broken.Encoder!.Name, broken.Fallback?.Name));
    }

    [Fact]
    public async Task Processor_NeverTestsTheGraphicsCard()
    {
        _h.Host.HardwareAcceleration = "nvenc";

        var choice = await _h.Service.ChooseEncoderAsync(TempLibrary.InLibrary with { Encoder = OptimizeSettings.EncoderSoftware }, CancellationToken.None);

        Assert.Equal("libx265", choice.Encoder!.Name);
        Assert.Empty(_h.Tools.Calls);
    }

    [Fact]
    public async Task GraphicsCard_WithoutAWorkingOne_StopsTheRunWithAReason()
    {
        var film = _h.Film();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeEncoder = OptimizeSettings.EncoderHardware };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Contains("hardware acceleration", _h.Service.Status().Message, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    // Undo and deleting originals.
    [Fact]
    public async Task Undo_PutsTheOriginalBack_AndTheFileIsNotOptimizedAgain()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var id = _h.Journal.All().Single().Id;
        _h.Host.Changed.Clear();

        var (found, problem) = _h.Service.Undo(id);

        Assert.True(found);
        Assert.Null(problem);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Undone, _h.Journal.All().Single().State);
        Assert.Equal([film.Path!], _h.Host.Changed);
        Assert.Equal(new OptimizeDoneDto(0, 0, 0, 0, 0, 0, 0, 0, Retryable: 1), _h.Service.Status().Totals);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public void Undo_OfAnUnknownResult_IsNotFound()
    {
        Assert.Equal((false, null), _h.Service.Undo("nope"));
    }

    [Fact]
    public async Task Undo_AndDeleting_WaitUntilTheOptimizerIsStopped()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        Assert.True(_h.Activity.TryBegin());

        var (_, problem) = _h.Service.Undo(record.Id);
        var deleted = _h.Service.DeleteOriginals(null)!;

        Assert.NotNull(problem);
        Assert.Equal(0, deleted.Deleted);
        Assert.Single(deleted.Problems);
        Assert.True(File.Exists(record.Original));
        Assert.Equal((byte)'N', TempLibrary.First(record.Final));
    }

    [Fact]
    public async Task DeletingOriginals_FreesTheSpace_ButKeepsAnyWhoseOptimizedFileChanged()
    {
        var heat = _h.Film("Heat (1995)");
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var records = _h.Journal.All();
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');

        var deleted = _h.Service.DeleteOriginals(null)!;

        // Not a problem to read past: named, for the admin to be asked about by itself.
        Assert.Equal((1, 1000L), (deleted.Deleted, deleted.Freed));
        Assert.Empty(deleted.Problems);
        var asked = Assert.Single(deleted.Replaced!);
        Assert.Equal(("Ronin (1998)", 1000L, OptimizeFiles.Print(ronin.Path!)), (asked.Name, asked.Size, asked.Seen));
        Assert.False(File.Exists(records.Single(r => r.Source == heat.Path).Original));
        Assert.True(File.Exists(records.Single(r => r.Source == ronin.Path).Original));
        Assert.False(_h.Service.Status().Recent.Single(r => r.Name == "Heat (1995)").CanUndo);
    }

    [Fact]
    public async Task TheOriginalOfAFileSinceReplaced_IsDeletedOnlyOnceTheAdminAgreesToThatOne()
    {
        // As an upgrade by Radarr leaves things: another, bigger file where the optimized one was. Beside it, a file
        // that wasn't replaced and is as old.
        var ronin = _h.Film("Ronin (1998)");
        var heat = _h.Film("Heat (1995)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single(r => r.Source == ronin.Path);
        var other = _h.Journal.All().Single(r => r.Source == heat.Path);
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');

        // Not by age, however old: a run never asks, and Lumen hasn't checked the file that's there now.
        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeOriginalsDays = 30 };
        _h.Scanner.Files.Clear();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(other.Original));
        Assert.True(File.Exists(record.Original));

        var first = _h.Service.DeleteOriginals(null, _h.Service.Status().Totals.OriginalsSet)!;
        Assert.Equal(0, first.Deleted);
        Assert.True(File.Exists(record.Original));
        var asked = Assert.Single(first.Replaced!);

        var agreed = _h.Service.DeleteReplaced([asked]);

        Assert.Equal((1, 1000L), (agreed.Deleted, agreed.Freed));
        Assert.Empty(agreed.Problems);
        Assert.False(File.Exists(record.Original));
        Assert.NotNull(_h.Journal.Find(record.Id)!.OriginalDeletedAt);
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
        Assert.Equal(0, _h.Service.Status().Totals.OriginalsKept);
    }

    [Fact]
    public async Task AgreeingToAReplacedFile_DeletesNothingOnceThatFileHasChangedAgain_OrWasNeverShown()
    {
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        var asked = Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!);

        // The file the admin checked is replaced once more before their answer arrives.
        TempLibrary.Write(ronin.Path!, 700, (byte)'V');
        var late = _h.Service.DeleteReplaced([asked]);
        Assert.Equal(0, late.Deleted);
        Assert.Contains("changed again", Assert.Single(late.Problems), StringComparison.Ordinal);

        // An answer made up without the question: no fingerprint, or one of no file there.
        Assert.Equal(0, _h.Service.DeleteReplaced([asked with { Seen = string.Empty }]).Deleted);
        Assert.Equal(0, _h.Service.DeleteReplaced([asked with { Seen = "0000" }]).Deleted);
        Assert.Equal(0, _h.Service.DeleteReplaced([asked with { Id = "no-such-result" }]).Deleted);
        Assert.True(File.Exists(record.Original));
    }

    [Fact]
    public async Task AgreeingToReplacedOnes_NeverTakesAnOriginalWhoseOptimizedFileIsInPlaceOrGone()
    {
        var heat = _h.Film("Heat (1995)");
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var records = _h.Journal.All();
        var inPlace = OptimizeFiles.Print(heat.Path!)!;
        File.Delete(ronin.Path!);

        // Even with the fingerprint of the very file that's there.
        var agreed = _h.Service.DeleteReplaced(records.Select(r => new OptimizeReplacedDto(r.Id, r.Name, r.SourceSize, inPlace)).ToList());

        Assert.Equal(0, agreed.Deleted);
        Assert.Equal(2, agreed.Problems.Count);
        Assert.All(records, r => Assert.True(File.Exists(r.Original)));
        Assert.Equal((byte)'N', TempLibrary.First(heat.Path!));
    }

    [Fact]
    public async Task OneQuestion_NamesNoMoreReplacedFilesThanItCanShow_AndSaysHowManyAreLeft()
    {
        var films = Enumerable.Range(1, OptimizeService.ReplacedPerQuestion + 2).Select(i => _h.Film($"Film {i:00}")).ToList();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        foreach (var film in films)
        {
            TempLibrary.Write(film.Path!, 700, (byte)'U');
        }

        var first = _h.Service.DeleteOriginals(null)!;

        Assert.Equal(OptimizeService.ReplacedPerQuestion, first.Replaced!.Count);
        Assert.Equal(2, first.ReplacedMore);
        Assert.Equal(("Film 01", films[0].Path), (first.Replaced[0].Name, first.Replaced[0].File));

        // An admin who kept those is asked about the ones after them, not the same ones again.
        var next = _h.Service.DeleteOriginals(null, null, OptimizeService.ReplacedPerQuestion)!;
        Assert.Equal((2, 0), (next.Replaced!.Count, next.ReplacedMore));
        Assert.DoesNotContain(next.Replaced, r => first.Replaced.Any(f => f.Id == r.Id));
        var past = _h.Service.DeleteOriginals(null, null, 500)!;
        Assert.Equal((0, 0), (past.Replaced!.Count, past.ReplacedMore));
        Assert.Equal(first.Replaced.Count, _h.Service.DeleteOriginals(null, null, -3)!.Replaced!.Count);

        // Only those named go; the rest are asked about the next time.
        Assert.Equal(OptimizeService.ReplacedPerQuestion, _h.Service.DeleteReplaced(first.Replaced).Deleted);
        Assert.Equal(2, _h.Service.Status().Totals.OriginalsKept);
        Assert.Equal((2, 0), (_h.Service.DeleteOriginals(null)!.Replaced!.Count, _h.Service.DeleteOriginals(null)!.ReplacedMore));
    }

    [Fact]
    public async Task DeletingOneOriginal_LeavesTheOthers()
    {
        _h.Film("Heat (1995)");
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var records = _h.Journal.All();

        var deleted = _h.Service.DeleteOriginals(records[0].Id)!;

        Assert.Equal(1, deleted.Deleted);
        Assert.False(File.Exists(records[0].Original));
        Assert.True(File.Exists(records[1].Original));
    }

    // The endpoints.
    [Fact]
    public void Start_IsRefusedUntilTheOptimizerIsTurnedOn()
    {
        _h.Config = new PluginConfiguration();
        var tasks = Substitute.For<ITaskManager>();

        var result = Controller(tasks).Start();

        Assert.IsType<BadRequestObjectResult>(result.Result);
        tasks.DidNotReceive().QueueIfNotRunning<OptimizeTask>();
    }

    [Fact]
    public void Start_AndStop_GoThroughJellyfinsScheduledTask()
    {
        var tasks = Substitute.For<ITaskManager>();
        var controller = Controller(tasks);

        Assert.NotNull(controller.Start().Value);
        Assert.NotNull(controller.Stop().Value);

        tasks.Received(1).QueueIfNotRunning<OptimizeTask>();
        tasks.Received(1).CancelIfRunning<OptimizeTask>();
    }

    [Fact]
    public async Task UndoEndpoint_Is404ForAnUnknownResult_And409WhenItCannotBeUndone()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        var controller = Controller(Substitute.For<ITaskManager>());
        File.Delete(record.Original!);

        Assert.IsType<NotFoundResult>(controller.Undo("nope").Result);
        Assert.IsType<ConflictObjectResult>(controller.Undo(record.Id).Result);
    }

    [Fact]
    public async Task ThePreview_LeavesOutWhatTheOptimizerAlreadyDealtWith()
    {
        // Big enough for the rules, which read Jellyfin's database rather than these small files.
        var film = OptimizeTestData.File("Heat (1995)", path: _h.Library.Film(1000));
        _h.Scanner.Files.Add(film);
        var controller = Controller(Substitute.For<ITaskManager>());

        var before = (await controller.Preview(null, CancellationToken.None)).Value!;
        _h.Journal.Save(new OptimizeRecord("j", film.ItemId, film.Name, film.Path!, film.Path!, null, "w", film.Size!.Value, 0, "h264", "hevc", "libx265", OptimizeState.NoSaving, "bigger", TestData.Now));
        var after = (await controller.Preview(null, CancellationToken.None)).Value!;

        Assert.Equal(1, before.Preview!.Candidates.Files);
        Assert.Equal(0, after.Preview!.Candidates.Files);
        Assert.Equal("TriedBefore", Assert.Single(after.Preview.Skipped).Reason);
    }

    [Fact]
    public void TheScheduledTask_RunsNightly_AndIsLumens()
    {
        var task = new OptimizeTask(_h.Service);

        var trigger = Assert.Single(task.GetDefaultTriggers());
        Assert.Equal(TaskTriggerInfoType.DailyTrigger, trigger.Type);
        Assert.Equal(TimeSpan.FromHours(2).Ticks, trigger.TimeOfDayTicks);
        Assert.NotNull(trigger.MaxRuntimeTicks);
        Assert.Equal("Lumen", task.Category);
        Assert.Equal("LumenOptimize", task.Key);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private OptimizeController Controller(ITaskManager tasks) => new(_h.Storage, _h.ConfigStore, _h.Service, _h.Journal, tasks);

    private sealed class Progress : IProgress<double>
    {
        public double Last { get; private set; }

        public void Report(double value) => Last = value;
    }
}
