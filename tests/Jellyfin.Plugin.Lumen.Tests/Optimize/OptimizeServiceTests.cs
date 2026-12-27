using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public sealed class OptimizeServiceTests : IDisposable
{
    private readonly OptimizeHarness _h = new();
    private readonly Progress _progress = new();

    public void Dispose()
    {
        OptimizeFiles.DrivesForTests.Value = null;
        OptimizeFiles.MoveForTests.Value = null;
        _h.Dispose();
    }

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
    public async Task WhetherAFilmsFolderIsADriveOfItsOwn_IsOnRecordBeforeItsFilesMove()
    {
        var film = _h.Film("Heat (1995)");
        var other = _h.Film("Ronin (1998)");
        var drive = OptimizeFiles.RealPath(Path.GetDirectoryName(film.Path!)!)!;
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive> { [drive] = new("ext4", 5000) };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal([(OptimizeState.Swapping, 5000L), (OptimizeState.Done, 5000L)], _h.Journal.Saves.Where(r => r.Source == film.Path).Select(r => (r.State, r.Drive?.Size ?? 0)));
        Assert.All(_h.Journal.Saves.Where(r => r.Source == other.Path), r => Assert.Null(r.Drive));

        // A history from before this was noted: an Undo looks for itself, before it moves anything.
        var record = _h.Journal.All().Single(r => r.Source == film.Path);
        _h.Journal.Save(record with { Drive = null });
        _h.Journal.Saves.Clear();
        Assert.Null(_h.Service.Undo(record.Id).Problem);

        var begun = _h.Journal.Saves[0];
        Assert.Equal((true, 5000L), (begun.Undoing, begun.Drive?.Size ?? 0));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task ADriveGoingOfflineAsItsFilmIsSwapped_LeavesTheOriginalAside_UntilTheRunAfterItIsBack()
    {
        var film = _h.Film("Heat (1995)");
        var drive = OptimizeFiles.RealPath(Path.GetDirectoryName(film.Path!)!)!;
        var there = true;
        OptimizeFiles.DrivesForTests.Value = () => there ? new Dictionary<string, OptimizeDrive> { [drive] = new("ext4", 5000) } : new Dictionary<string, OptimizeDrive>();
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (to == film.Path)
            {
                there = false;
                throw new IOException("Input/output error");
            }

            File.Move(from, to);
        };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        OptimizeFiles.MoveForTests.Value = null;

        var open = _h.Journal.All().Single();
        Assert.Equal(OptimizeState.Swapping, open.State);
        Assert.Contains("looks offline", open.Reason, StringComparison.Ordinal);

        // Still offline at the next run: the original stays aside.
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal(OptimizeState.Swapping, _h.Journal.Find(open.Id)!.State);
        Assert.Equal((byte)'O', TempLibrary.First(open.Original!));
        Assert.False(File.Exists(film.Path));

        there = true;
        _h.Config = new PluginConfiguration();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal(OptimizeState.Failed, _h.Journal.Find(open.Id)!.State);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task AnUndo_InAFolderThatIsNoLongerADrive_GoesAhead()
    {
        // The drive's films were copied into an ordinary folder of the same name.
        var film = _h.Film("Heat (1995)");
        var drive = OptimizeFiles.RealPath(Path.GetDirectoryName(film.Path!)!)!;
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive> { [drive] = new("ext4", 5000) };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive>();

        Assert.Null(_h.Service.Undo(_h.Journal.All().Single().Id).Problem);

        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task AnUndo_OfAFilmWhoseDrivesFolderHasGone_ChangesNothing()
    {
        var film = _h.Film("Heat (1995)");
        var drive = OptimizeFiles.RealPath(Path.GetDirectoryName(film.Path!)!)!;
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive> { [drive] = new("ext4", 5000) };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive>();
        Directory.Delete(drive, true);
        var record = _h.Journal.All().Single();

        Assert.Contains("is gone", _h.Service.Undo(record.Id).Problem, StringComparison.Ordinal);

        Assert.False(_h.Journal.Find(record.Id)!.Undoing);
        Assert.False(Directory.Exists(drive));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Fact]
    public async Task ARun_TakesOnlyTheFilesInTheLibrariesItWasGiven()
    {
        _h.Host.LibrariesOf[_h.Library.Root] = [OptimizeTestData.Movies, OptimizeTestData.Shows];
        var film = _h.Film("Heat (1995)");
        var episode = InLibraries(_h.Film("The Wire S01E01"), OptimizeTestData.Shows);
        var shared = InLibraries(_h.Film("Shared"), OptimizeTestData.Shows, OptimizeTestData.Movies);
        var stray = InLibraries(_h.Film("Stray"));

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // In either of its libraries is enough; in none of the chosen ones, or in no library at all, the file isn't read.
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal((byte)'N', TempLibrary.First(shared.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(episode.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(stray.Path!));
        Assert.Equal(2, _h.Tools.Encodes.Count);
        Assert.DoesNotContain(_h.Tools.Calls, call => call.Contains(episode.Path!) || call.Contains(stray.Path!));
        Assert.Equal([film.Path!, shared.Path!], _h.Journal.All().Select(r => r.Source).Order(StringComparer.Ordinal));

        // Chosen later, it's taken at the next run.
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = [OptimizeTestData.Shows.ToString("D")] };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(episode.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(stray.Path!));
    }

    [Fact]
    public async Task AFileTheDiskHasNoRoomFor_WaitsForRoom_SaysSo_AndIsTakenOnceThereIs()
    {
        // The bigger one would eat into what's left free; the smaller one, reached after it, still fits.
        var big = _h.Film("Heat (1995)", 2000);
        var small = _h.Film("Ronin (1998)", 1000);
        var room = 1500 + OptimizeRunner.LeastReserve;
        _h.Runner.DiskSpace = _ => (room, 1L << 30);

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(big.Path!));
        Assert.Equal((byte)'N', TempLibrary.First(small.Path!));
        Assert.Equal(
            "1 file optimized, 1 waiting for free disk space. A file needs its own size free on its disk, on top of the 5% (512 MB to 50 GB) Lumen leaves.",
            _h.Service.Status().Message);

        room = 2000 + OptimizeRunner.LeastReserve;
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(big.Path!));
    }

    [Fact]
    public async Task AFileWhoseFolderHasLeftTheChosenLibrariesSinceTheScan_IsLeftAlone_ThoughAnotherLibraryHasIt()
    {
        // The scan still says Movies; in Jellyfin the folder is now only in Shows, which isn't chosen.
        var film = _h.Film();
        _h.Host.LibrariesOf[_h.Library.Root] = [OptimizeTestData.Shows];

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.DoesNotContain(_h.Tools.Calls, c => c.Any(a => a.Contains(_h.Library.Root, StringComparison.Ordinal)));
        Assert.Empty(_h.Journal.All());
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.False(Directory.Exists(Path.Combine(_h.Library.Root, ".lumen")));
        Assert.Equal("0 files optimized, 1 left for next time.", _h.Service.Status().Message);

        // Back in a chosen library, it's taken.
        _h.Host.LibrariesOf[_h.Library.Root] = [OptimizeTestData.Shows, OptimizeTestData.Movies];
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task TurnedOnWithNoLibrary_ARunOptimizesNothing_AndSaysWhy()
    {
        _h.Config = new PluginConfiguration { OptimizeEnabled = true };
        var film = _h.Film();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Calls);
        Assert.Empty(_h.Journal.All());
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Contains(OptimizeSettings.NoLibraries, _h.Service.Status().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileOptimizedInALibraryNoLongerChosen_CanStillBeUndone_AndItsOriginalDeleted()
    {
        var film = _h.Film("Heat (1995)");
        var other = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = [OptimizeTestData.Shows.ToString("N")] };
        var records = _h.Journal.All().ToDictionary(r => r.Source);

        // The choice narrows what a run takes up, not what can be done with what it did.
        Assert.Equal((true, null), _h.Service.Undo(records[film.Path!].Id));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        _h.Service.DeleteOriginals(null);

        Assert.False(File.Exists(records[other.Path!].Original));
        Assert.Equal((byte)'N', TempLibrary.First(other.Path!));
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
        Assert.Equal(new OptimizeDoneDto(1, 600, 1, 1000, 0, 0, 1, 0, Retryable: 2, Before: 1000, After: 400), status.Totals with { OriginalsSet = string.Empty });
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

        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 200 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(original));

        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.False(File.Exists(original));
        var record = _h.Journal.All().Single();
        Assert.NotNull(record.OriginalDeletedAt);
        Assert.False(record.OriginalKept);
        Assert.Equal(new OptimizeDoneDto(1, 600, 0, 0, 0, 0, 0, 0, Before: 1000, After: 400), _h.Service.Status().Totals);
    }

    [Fact]
    public async Task OriginalsDue_CountsTheOnesTheNextRunWouldDelete_WithThatNumberOfDays()
    {
        _h.Film("Heat");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        _h.Time.Advance(TimeSpan.FromDays(20));
        _h.Film("Ronin");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        _h.Time.Advance(TimeSpan.FromDays(10));
        var all = _h.Journal.All();
        Assert.Equal(2, all.Count(r => r.OriginalKept));

        Assert.Equal(new OptimizeDueDto(2, all.Sum(r => r.SourceSize)), _h.Service.OriginalsDue(7));
        Assert.Equal(1, _h.Service.OriginalsDue(30)!.Count);
        Assert.Equal(new OptimizeDueDto(0, 0), _h.Service.OriginalsDue(31));

        // What no setting offers is answered as the nearest one that is, not with an error.
        Assert.Equal(2, _h.Service.OriginalsDue(0)!.Count);
        Assert.Equal(0, _h.Service.OriginalsDue(int.MaxValue)!.Count);

        // One already set to be deleted goes by its own day, whatever the number is.
        var held = all[0] with { OriginalDueAt = _h.Time.GetUtcNow().AddDays(7), ReplacedSeen = "seen" };
        _h.Journal.Save(held);
        Assert.Equal(new OptimizeDueDto(1, all[1].SourceSize), _h.Service.OriginalsDue(7));

        // And one kept after all stays until that day is over.
        _h.Journal.Save(held with { ReplacedSeen = null });
        Assert.Equal(1, _h.Service.OriginalsDue(7)!.Count);
        _h.Journal.Save(all[0]);

        // One whose disk was away for a while, and is back: the run finds it again, and keeps it a week longer.
        _h.Journal.Save(all[0] with { OriginalDeletedAt = _h.Time.GetUtcNow() });
        Assert.Equal(1, _h.Service.OriginalsDue(7)!.Count);
        _h.Journal.Save(all[0]);

        // One whose Undo was cut off: the run finishes that, or keeps the original a week longer.
        _h.Journal.Save(all[0] with { Undoing = true });
        Assert.Equal(1, _h.Service.OriginalsDue(7)!.Count);
        _h.Journal.Save(all[0]);

        // With no history to read it isn't "none".
        _h.Journal.Unusable = true;
        Assert.Null(_h.Service.OriginalsDue(7));
        Assert.IsType<ConflictObjectResult>(Controller(Substitute.For<ITaskManager>()).OriginalsDue(7).Result);
        _h.Journal.Unusable = false;

        // Only asked: nothing is deleted by it. The run with that number saved deletes just those.
        Assert.All(all, r => Assert.True(File.Exists(r.Original)));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(_h.Journal.All(), r => r.OriginalDeletedAt is not null);
        Assert.Equal(0, _h.Service.OriginalsDue(30)!.Count);
        Assert.Equal(1, _h.Service.OriginalsDue(7)!.Count);
    }

    [Fact]
    public async Task AnOriginalPastItsDays_IsKept_WhileOptimizedFilesGoToAnotherFolder()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var original = _h.Journal.All().Single().Original!;
        _h.Time.Advance(TimeSpan.FromDays(60));

        // The page offers no days to choose here, and says nothing is deleted.
        _h.Config = new PluginConfiguration
        {
            OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen,
            OptimizeOriginalsDays = 30,
            OptimizeLocation = OptimizeSettings.InFolder,
            OptimizeFolder = Path.Combine(_h.Library.Base, "Optimized"),
        };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(original));
        Assert.True(_h.Journal.All().Single().OriginalKept);

        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.False(File.Exists(original));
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
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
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
        Assert.DoesNotContain(_h.Tools.Calls, c => c.Contains("hevc_nvenc"));
    }

    // Jellyfin's own limit on encoding threads (0 is none) holds, and so does the number of processors there are.
    [Theory]
    [InlineData(0, null, 18)]
    [InlineData(6, "6", 6)]
    [InlineData(64, "16", 18)]
    public async Task X265_WithoutItsWorkerThreads_IsToldHowManyToStart(int limit, string? threads, int pool)
    {
        _h.Film();
        _h.Service.Processors = 18;
        _h.Host.Threads = limit;
        _h.Tools.X265Says = "x265 [warning]: No thread pool allocated, --wpp disabled\nx265 [warning]: No thread pool allocated, --lookahead-slices disabled";

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var encode = _h.Tools.Calls.Single(c => c.Contains("-progress") && c.Contains("libx265")).ToList();
        Assert.Equal($"pools={pool}", encode[encode.IndexOf("-x265-params") + 1]);
        Assert.Equal(threads, encode.Contains("-threads") ? encode[encode.IndexOf("-threads") + 1] : null);
    }

    // Lowered, raised and taken away.
    [Theory]
    [InlineData(0, 4, null, 18, "4", 4)]
    [InlineData(4, 8, "4", 4, "8", 8)]
    [InlineData(4, 0, "4", 4, null, 18)]
    public async Task ALimitOnThreadsChangedDuringARun_HoldsFromTheNextFile(int first, int then, string? firstThreads, int firstPool, string? thenThreads, int thenPool)
    {
        _h.Film("One");
        _h.Film("Two");
        _h.Service.Processors = 18;
        _h.Host.Threads = first;
        _h.Tools.X265Says = "x265 [warning]: No thread pool allocated, --wpp disabled";
        _h.Tools.DuringEncode = () => _h.Host.Threads = then;

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var encodes = _h.Tools.Calls.Where(c => c.Contains("-x265-params")).Select(c => (After(c, "-threads"), After(c, "-x265-params")));
        Assert.Equal([(firstThreads, $"pools={firstPool}"), (thenThreads, $"pools={thenPool}")], encodes);

        static string? After(IReadOnlyList<string> args, string option) => args.SkipWhile(a => a != option).Skip(1).FirstOrDefault();
    }

    [Fact]
    public async Task X265_WhoseTestFails_IsLeftToItself()
    {
        _h.Service.Processors = 18;
        _h.Tools.X265Says = "x265 [warning]: No thread pool allocated, --wpp disabled";
        _h.Tools.X265TestPasses = false;

        var choice = await _h.Service.ChooseEncoderAsync(TempLibrary.InLibrary with { Encoder = OptimizeSettings.EncoderSoftware }, CancellationToken.None);

        Assert.Equal(new OptimizeEncoder("libx265"), choice.Encoder);
    }

    [Fact]
    public async Task X265_ThatStartsItsOwnWorkerThreads_IsLeftToIt()
    {
        _h.Film();
        _h.Tools.X265Says = "x265 [warning]: Source height < 720p; disabling lookahead-slices";

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Single(_h.Tools.Encodes);
        Assert.DoesNotContain(_h.Tools.Calls, c => c.Contains("-x265-params"));
    }

    [Fact]
    public async Task TheWorkerThreads_AreX265sAlone()
    {
        _h.Host.HardwareAcceleration = "nvenc";
        _h.Service.Processors = 8;
        _h.Tools.X265Says = "x265 [warning]: No thread pool allocated, --wpp disabled";

        var card = await _h.Service.ChooseEncoderAsync(TempLibrary.InLibrary, CancellationToken.None);
        _h.Tools.Calls.Clear();
        var h264 = await _h.Service.ChooseEncoderAsync(TempLibrary.InLibrary with { Codec = OptimizeSettings.H264, Encoder = OptimizeSettings.EncoderSoftware }, CancellationToken.None);

        Assert.Equal((0, 8), (card.Encoder!.Pool, card.Fallback!.Pool));
        Assert.Equal(new OptimizeEncoder("libx264"), h264.Encoder);
        Assert.Empty(_h.Tools.Calls);
    }

    [Fact]
    public async Task GraphicsCard_WithoutAWorkingOne_StopsTheRunWithAReason()
    {
        var film = _h.Film();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeEncoder = OptimizeSettings.EncoderHardware };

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

    // Making a file again at another quality.
    [Fact]
    public async Task Redo_WaitsUntilJellyfinSeesTheOriginalIsBack_ThenMakesThatFileFirst_AtTheQualitySavedNow()
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        var bigger = _h.Film("Ronin (1998)", size: 3000);
        Assert.True(Assert.Single(_h.Service.Status().Recent).CanRedo);

        Assert.Equal((true, null), await RedoAsync(record.Id));

        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal((OptimizeState.Undone, true), (_h.Journal.All().Single().State, _h.Journal.All().Single().Retry));

        // Jellyfin still describes the optimized file, as it does for a minute or so.
        Describe(film, 400, "hevc");
        var run = _h.Service.RunAsync(_progress, CancellationToken.None);
        await Until(() => _h.Service.Status().Message is not null);
        Assert.Equal("Waiting for Jellyfin to notice that the original of Heat (1995) is back", _h.Service.Status().Message);
        _h.Time.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(50);
        Assert.Single(_h.Tools.Encodes);

        // Its size comes first, and what's in it a moment later.
        _h.Host.Sizes[film.Path!] = 1000;
        Describe(film, 1000, "hevc");
        var looks = 0;
        _h.Host.DuringSizeOf = () =>
        {
            if (++looks == 3)
            {
                Describe(film, 1000, "h264");
            }
        };
        await Finish(run);

        Assert.Equal([record.Source, bigger.Path!], _h.Journal.All().Where(r => r.State == OptimizeState.Done).Select(r => r.Source));
        Assert.All(_h.Tools.EncodeArguments.Skip(1), a => Assert.Contains("-crf 20", a, StringComparison.Ordinal));
        Assert.Equal("2 files optimized.", _h.Service.Status().Message);
        Assert.All(_h.Service.Status().Recent, r => Assert.False(r.CanRedo));
    }

    [Fact]
    public async Task Redo_IsLeftForTheNextRun_WhenJellyfinDoesNotSeeTheOriginalInTime()
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        _h.Film("Ronin (1998)");
        Assert.Null((await RedoAsync(record.Id)).Problem);
        Describe(film, 400, "hevc");
        var from = _h.Time.GetUtcNow();
        var waited = TimeSpan.Zero;
        _h.Tools.DuringEncode = () => waited = _h.Time.GetUtcNow() - from;

        await Finish(_h.Service.RunAsync(_progress, CancellationToken.None));

        Assert.True(waited >= OptimizeService.BackWithin, $"{waited}");
        Assert.Equal("1 file optimized. Jellyfin hasn't noticed yet that the original of Heat (1995) is back, so it's left for the next run.", _h.Service.Status().Message);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));

        // That run waits for nothing: the Undo is long past.
        Describe(film, 1000, "h264");
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeSettings.Highest, _h.Journal.All()[^1].Quality);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("turned off")]
    public async Task ARunWaitingForAnOriginalToBeSeen_CanBeEnded(string how)
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        Assert.Null((await RedoAsync(record.Id)).Problem);
        Describe(film, 400, "hevc");
        using var stop = new CancellationTokenSource();
        var run = _h.Service.RunAsync(_progress, stop.Token);
        await Until(() => _h.Service.Status().Message is not null);

        if (how == "stopped")
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        else
        {
            _h.Config = new PluginConfiguration();
            _h.Time.Advance(TimeSpan.FromSeconds(10));
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(_h.Service.Status().Running);
        Assert.StartsWith(how == "stopped" ? "Stopped." : "The optimizer was turned off, so the run stopped.", _h.Service.Status().Message, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.True(_h.Journal.All().Single().Retry);
    }

    [Fact]
    public async Task ARunWaitingForAnOriginalToBeSeen_IsNotHeldUpLonger_ByAClockPutBack()
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        Assert.Null((await RedoAsync(record.Id)).Problem);
        Describe(film, 400, "hevc");
        _h.Journal.Save(_h.Journal.All().Single() with { At = _h.Time.GetUtcNow().AddHours(3) });
        var from = _h.Time.GetUtcNow();

        await Finish(_h.Service.RunAsync(_progress, CancellationToken.None));

        Assert.True(_h.Time.GetUtcNow() - from < TimeSpan.FromHours(1));
    }

    [Theory]
    [InlineData(600L, false)]
    [InlineData(599L, true)]
    public async Task Redo_NeedsRoomForTheNewFile_CountingWhatTheOptimizedOneFrees(long room, bool refused)
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        _h.Runner.DiskSpace = _ => (OptimizeRunner.LeastReserve + room, 1000);

        var (_, problem) = await RedoAsync(record.Id);

        Assert.Equal(refused, problem?.Contains("free space", StringComparison.Ordinal) ?? false);
        Assert.Equal((byte)(refused ? 'N' : 'O'), TempLibrary.First(film.Path!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARedoWhoseUndoWasCutOff_IsStillMadeAgain_UnlessPlainUndoFinishesIt(bool redo)
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        Assert.Null((await RedoAsync(record.Id)).Problem);

        // As the history stood while the files were being moved.
        var begun = _h.Journal.Saves.Last(r => r.Undoing);
        Assert.True(begun.Retry);
        _h.Journal.Save(begun);
        if (!redo)
        {
            Assert.Null(_h.Service.Undo(record.Id).Problem);
        }

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)(redo ? 'N' : 'O'), TempLibrary.First(film.Path!));
    }

    [Theory]
    [InlineData("off", "Turn the optimizer on")]
    [InlineData("quality", "already made at the quality")]
    [InlineData("codec", "format has been changed")]
    [InlineData("folder", "another folder")]
    [InlineData("library", "library isn't turned on")]
    [InlineData("deleted", "original is still kept")]
    [InlineData("undone", "original is still kept")]
    [InlineData("newer", "newer result")]
    [InlineData("running", "Stop the optimizer")]
    public async Task Redo_IsRefused_WithNothingMoved_WhereARunWouldLeaveTheFileAlone(string why, string says)
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        switch (why)
        {
            case "off":
                _h.Config.OptimizeEnabled = false;
                break;
            case "quality":
                _h.Config.OptimizeQuality = OptimizeSettings.Standard;
                break;
            case "codec":
                _h.Config.OptimizeCodec = OptimizeSettings.H264;
                break;
            case "folder":
                _h.Config.OptimizeLocation = OptimizeSettings.InFolder;
                break;
            case "library":
                _h.Config.OptimizeLibraries = [OptimizeTestData.Shows.ToString("N")];
                break;
            case "deleted":
                Assert.Equal(1, _h.Service.DeleteOriginals(null)!.Deleted);
                break;
            case "undone":
                Assert.Null(_h.Service.Undo(record.Id).Problem);
                break;
            case "newer":
                _h.Journal.Save(record with { Id = "later", State = OptimizeState.Failed, Original = null });
                break;
            case "running":
                Assert.True(_h.Activity.TryBegin());
                break;
        }

        var before = (TempLibrary.First(film.Path!), _h.Journal.Find(record.Id));

        Assert.Equal(why == "running", _h.Service.Status().Recent.Single(r => r.Id == record.Id).CanRedo);
        var (found, problem) = await RedoAsync(record.Id);

        Assert.True(found);
        Assert.Contains(says, problem, StringComparison.Ordinal);

        // A run is what deletes originals for their age, and this one was just asked for: it's left alone for some days.
        var after = _h.Journal.Find(record.Id)!;
        Assert.Equal(why == "running", after.OriginalDueAt > _h.Time.GetUtcNow());
        Assert.Equal(before, (TempLibrary.First(film.Path!), after with { OriginalDueAt = before.Item2!.OriginalDueAt }));
    }

    [Theory]
    [InlineData(null, "no graphics-card encoding set up")]
    [InlineData("nvenc", "couldn't encode HEVC in a test")]
    public async Task Redo_IsRefused_WithNothingMoved_WithNoEncoderToMakeItWith(string? acceleration, string says)
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        _h.Config.OptimizeEncoder = OptimizeSettings.EncoderHardware;
        _h.Host.HardwareAcceleration = acceleration;
        _h.Tools.HardwareTestPasses = false;

        var (found, problem) = await RedoAsync(record.Id);

        Assert.True(found);
        Assert.Contains(says, problem, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was changed.", problem, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal(record, _h.Journal.Find(record.Id));
    }

    [Fact]
    public async Task Redo_WhileARunIsJustEnding_StillKeepsTheOriginal()
    {
        var (film, record) = await OptimizedThenSetToHighestAsync();
        Assert.True(_h.Activity.TryBegin());

        // The run is still going when Redo looks first, and over once the files are free.
        Task<(bool Found, string? Problem)> press;
        using (var held = new ManualResetEventSlim())
        using (var free = new ManualResetEventSlim())
        {
            var holder = Task.Run(() =>
            {
                lock (OptimizeFiles.Gate)
                {
                    held.Set();
                    free.Wait(TimeSpan.FromSeconds(10));
                }
            });
            held.Wait(TimeSpan.FromSeconds(10));
            press = Task.Run(() => RedoAsync(record.Id));
            await Task.Delay(200);
            _h.Activity.End(null);
            free.Set();
            await holder;
        }

        Assert.StartsWith("Stop the optimizer first.", (await press).Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.True(_h.Journal.Find(record.Id)!.OriginalDueAt > _h.Time.GetUtcNow());
    }

    [Fact]
    public async Task OfSeveralToMakeAgain_TheOneAskedForLastGoesFirst()
    {
        var small = _h.Film();
        var big = _h.Film("Ronin (1998)", size: 3000);
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        _h.Config.OptimizeQuality = OptimizeSettings.Highest;
        foreach (var path in new[] { big.Path!, small.Path! })
        {
            _h.Time.Advance(TimeSpan.FromMinutes(1));
            Assert.Null((await RedoAsync(_h.Journal.All().Single(r => r.Source == path).Id)).Problem);
        }

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal([small.Path!, big.Path!], _h.Journal.All().Where(r => r.State == OptimizeState.Done).Select(r => r.Source));
    }

    [Fact]
    public async Task RedoEndpoint_StartsARun_OnlyOnceTheOriginalIsBack()
    {
        var (_, record) = await OptimizedThenSetToHighestAsync();
        var tasks = Substitute.For<ITaskManager>();
        var controller = Controller(tasks);

        Assert.IsType<NotFoundResult>((await controller.Redo("nope", CancellationToken.None)).Result);
        _h.Config.OptimizeEnabled = false;
        Assert.IsType<ConflictObjectResult>((await controller.Redo(record.Id, CancellationToken.None)).Result);
        tasks.DidNotReceive().QueueIfNotRunning<OptimizeTask>();

        _h.Config.OptimizeEnabled = true;
        Assert.True(Assert.Single((await controller.Redo(record.Id, CancellationToken.None)).Value!.Recent).Retry);
        tasks.Received(1).QueueIfNotRunning<OptimizeTask>();
    }

    [Fact]
    public void Undo_OfAnUnknownResult_IsNotFound()
    {
        Assert.Equal((false, null), _h.Service.Undo("nope"));
    }

    [Fact]
    public void TheStatus_SaysAboutHowLongTheFileStillHas()
    {
        Assert.Null(_h.Service.Status().SecondsLeft);
        Assert.True(_h.Activity.TryBegin());
        _h.Activity.File("Heat (1995)");
        _h.Time.Advance(TimeSpan.FromMinutes(10));
        _h.Activity.Progress(OptimizeActivity.EncodeShare / 5);

        var status = _h.Service.Status();

        Assert.Equal(40 * 60, status.SecondsLeft);
        _h.Activity.End(null);
        Assert.Null(_h.Service.Status().SecondsLeft);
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
    public async Task TheOriginalOfAFileSinceReplaced_IsHeldADayOnceTheAdminAgreesToThatOne_AndOnlyThenDeleted()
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
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        _h.Scanner.Files.Clear();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(other.Original));
        Assert.True(File.Exists(record.Original));

        var first = _h.Service.DeleteOriginals(null, _h.Service.Status().Totals.OriginalsSet)!;
        Assert.Equal(0, first.Deleted);
        Assert.True(File.Exists(record.Original));
        var asked = Assert.Single(first.Replaced!);

        var agreed = _h.Service.HoldReplaced([asked]);

        // Agreed to, and nothing deleted yet: held, for a day in which it can be kept after all.
        Assert.Equal((0, 0L, 1, 1000L), (agreed.Deleted, agreed.Freed, agreed.Held, agreed.HeldSize));
        Assert.Empty(agreed.Problems);
        Assert.True(File.Exists(record.Original));
        var totals = _h.Service.Status().Totals;
        Assert.Equal((1, 1, 1000L), (totals.OriginalsKept, totals.OriginalsHeld, totals.OriginalsHeldSize));
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeService.HoldFor, totals.OriginalsHeldUntil);

        // Not asked about again while it's held, and not twice.
        var again = _h.Service.DeleteOriginals(null, totals.OriginalsSet)!;
        Assert.Equal((0, 0), (again.Deleted, again.Replaced!.Count));
        Assert.Contains("already held", Assert.Single(_h.Service.HoldReplaced([asked]).Problems), StringComparison.Ordinal);

        // A run before the day is up leaves it; the first one after deletes it, the library's file untouched.
        _h.Time.Advance(OptimizeService.HoldFor - TimeSpan.FromHours(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
        Assert.True(_h.Journal.Find(record.Id)!.Held);

        _h.Time.Advance(TimeSpan.FromHours(2));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
        var gone = _h.Journal.Find(record.Id)!;
        Assert.Equal((_h.Time.GetUtcNow(), false), (gone.OriginalDeletedAt, gone.Held));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
        Assert.Equal((0, 0), (_h.Service.Status().Totals.OriginalsKept, _h.Service.Status().Totals.OriginalsHeld));
    }

    [Fact]
    public async Task AHeldOriginalWhoseDayRunsOut_WhileARunIsPuttingAnotherFileRight_IsLeftForTheNextRun()
    {
        // Putting a file right can take minutes with the files locked, and a "keep after all" pressed in those minutes
        // waits for the lock: the day is measured to when the run began, so that press still counts.
        var (_, record, _) = await HeldAsync();
        var heat = _h.Film("Heat (1995)");
        var plan = _h.Library.Plan(heat.Path!, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(plan.Source, plan.Original!);
        File.Copy(plan.Work, plan.Final);
        _h.Journal.Save(OptimizeFilesTests.Record(plan, OptimizeState.Swapping));
        _h.Time.Advance(OptimizeService.HoldFor - TimeSpan.FromMinutes(1));
        OptimizeFiles.FlushForTests.Value = _ =>
        {
            _h.Time.Advance(TimeSpan.FromMinutes(10));
            return true;
        };

        try
        {
            await _h.Service.RunAsync(_progress, CancellationToken.None);
        }
        finally
        {
            OptimizeFiles.FlushForTests.Value = null;
        }

        Assert.Equal(OptimizeState.Done, _h.Journal.Find("job1")!.State);
        Assert.True(File.Exists(record.Original));
        Assert.True(_h.Journal.Find(record.Id)!.Held);
        Assert.Null(_h.Service.KeepHeld());
        Assert.False(_h.Journal.Find(record.Id)!.Held);
    }

    // The ways back from agreeing, in the day the original is held.
    [Fact]
    public async Task AHeldOriginal_CanBeKeptAfterAll_AndIsThenAsIfNeverAgreedTo()
    {
        var (ronin, record, asked) = await HeldAsync();

        // No file is touched, so this doesn't wait for a run in progress to end.
        Assert.True(_h.Activity.TryBegin());
        Assert.Null(_h.Service.KeepHeld());
        _h.Activity.End(null);

        Assert.False(_h.Journal.Find(record.Id)!.Held);
        Assert.Equal((1, 0, null), (_h.Service.Status().Totals.OriginalsKept, _h.Service.Status().Totals.OriginalsHeld, _h.Service.Status().Totals.OriginalsHeldUntil));
        _h.Time.Advance(TimeSpan.FromDays(3));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Null(_h.Journal.Find(record.Id)!.OriginalDeletedAt);

        // Asked about again like any other, with the same file to agree for.
        Assert.Equal(asked, Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeldOriginal_IsKeptAfterAll_WhenTheFileThatReplacedItsHasGone_AndUndoPutsItBack(bool afterTheDay)
    {
        // What holding it is for: the import that put the other file there fell through, and took that file with it.
        var (ronin, record, _) = await HeldAsync();
        File.Delete(ronin.Path!);
        TempLibrary.Artwork(ronin.Path!);

        _h.Time.Advance(afterTheDay ? TimeSpan.FromDays(2) : TimeSpan.FromHours(1));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var kept = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false, null), (kept.OriginalKept, kept.Held, kept.OriginalDeletedAt));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));

        var (found, problem) = _h.Service.Undo(record.Id);

        Assert.Equal((true, null), (found, problem));
        Assert.Equal((byte)'O', TempLibrary.First(ronin.Path!));
        Assert.Equal(1000, new FileInfo(ronin.Path!).Length);
        Assert.Equal(OptimizeState.Undone, _h.Journal.Find(record.Id)!.State);
    }

    [Fact]
    public async Task AHeldOriginal_IsKeptAfterAll_WhenTheLibrarysFileChangedAgain_OrTheKeptFileIsNoLongerTheOriginal()
    {
        var (ronin, record, _) = await HeldAsync();
        var heat = _h.Film("Heat (1995)");
        _h.Scanner.Files.Clear();
        _h.Scanner.Files.Add(heat);
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var other = _h.Journal.All().Single(r => r.Source == heat.Path);
        TempLibrary.Write(heat.Path!, 700, (byte)'U');
        Assert.Equal(1, _h.Service.HoldReplaced([Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!)]).Held);

        // One's library file is replaced once more; the other's kept file is overwritten with something else.
        TempLibrary.Write(ronin.Path!, 700, (byte)'V');
        TempLibrary.Write(other.Original!, 1000, (byte)'X');
        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.All([record, other], r =>
        {
            Assert.True(File.Exists(r.Original));
            Assert.Equal((true, false), (_h.Journal.Find(r.Id)!.OriginalKept, _h.Journal.Find(r.Id)!.Held));
        });
        Assert.Equal(0, _h.Service.Status().Totals.OriginalsHeld);
    }

    [Fact]
    public async Task AnOriginalOutOfReachAtARun_LosesItsAgreementThere_AndDoesNotGetItBackWithTheFile()
    {
        // Its disk drops out of a pool while Lumen's folder stays in sight: a run takes the original for deleted, so
        // it's no longer counted as kept or held. The agreement must not come back into force with the file.
        var (ronin, record, _) = await HeldAsync();
        var away = record.Original + ".offline";
        File.Move(record.Original!, away);
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var lost = _h.Journal.Find(record.Id)!;
        Assert.NotNull(lost.OriginalDeletedAt);
        Assert.Null(lost.ReplacedSeen);

        File.Move(away, record.Original!);
        _h.Time.Advance(TimeSpan.FromDays(3));
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var back = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false, null), (back.OriginalKept, back.Held, back.OriginalDeletedAt));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task AnAgreementLeftOnARecordWhoseOriginalIsOutOfReach_IsTakenBackByKeeping_AndNeverActedOn()
    {
        // The same, with the stale agreement still on the record (as a journal write that failed would leave it).
        var (_, record, _) = await HeldAsync();
        var held = _h.Journal.Find(record.Id)!;
        var away = record.Original + ".offline";
        File.Move(record.Original!, away);
        _h.Journal.Save(held with { OriginalDeletedAt = _h.Time.GetUtcNow() });
        Assert.Equal(0, _h.Service.Status().Totals.OriginalsHeld);

        Assert.Null(_h.Service.KeepHeld());

        Assert.Null(_h.Journal.Find(record.Id)!.ReplacedSeen);
        File.Move(away, record.Original!);
        _h.Time.Advance(TimeSpan.FromDays(3));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
    }

    [Fact]
    public async Task AnAgreementLeftOnARecordWhoseOriginalWasOutOfReach_IsDroppedWhenTheOriginalIsBack_NotActedOn()
    {
        // No Keep this time: the run that finds the original back is what must not take the old agreement up again.
        var (ronin, record, _) = await HeldAsync();
        var away = record.Original + ".offline";
        File.Move(record.Original!, away);
        _h.Journal.Save(_h.Journal.Find(record.Id)! with { OriginalDeletedAt = _h.Time.GetUtcNow() });
        File.Move(away, record.Original!);
        _h.Time.Advance(TimeSpan.FromDays(3));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var back = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false, null), (back.OriginalKept, back.Held, back.ReplacedSeen));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task KeepingAfterAll_ThatCannotBeWritten_StillKeepsTheOriginalWhileJellyfinRuns_AndIsWrittenLater()
    {
        var (_, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;

        // No note can be left either: only memory keeps it, and the admin is told how long that lasts.
        Directory.CreateDirectory(OptimizeFiles.KeepNote(record));
        Assert.Contains("until Jellyfin restarts", _h.Service.KeepHeld(), StringComparison.Ordinal);
        Directory.Delete(OptimizeFiles.KeepNote(record));

        // Still held on record, and past its day with the same file in the library: not deleted all the same.
        _h.Time.Advance(TimeSpan.FromDays(2));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(_h.Journal.Find(record.Id)!.Held);
        Assert.True(File.Exists(record.Original));

        _h.Journal.Fails = null;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((true, false), (_h.Journal.Find(record.Id)!.OriginalKept, _h.Journal.Find(record.Id)!.Held));
        Assert.True(File.Exists(record.Original));

        // Agreed to afresh, it is held again like any other.
        Assert.Equal(1, _h.Service.HoldReplaced([Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!)]).Held);
        _h.Time.Advance(TimeSpan.FromDays(2));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task KeepingAfterAll_ThatCannotBeWritten_StillKeepsTheOriginal_AfterJellyfinRestarts()
    {
        var (ronin, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;

        var told = _h.Service.KeepHeld();

        Assert.Contains("left a note", told, StringComparison.Ordinal);
        Assert.DoesNotContain("until Jellyfin restarts", told, StringComparison.Ordinal);
        Assert.True(File.Exists(OptimizeFiles.KeepNote(record)));

        // The disk is put right and Jellyfin restarted: the history still says held, the day is over, and the file
        // agreed for is still the one in the library.
        _h.Journal.Fails = null;
        var restarted = _h.Restarted();
        _h.Time.Advance(TimeSpan.FromDays(2));
        Assert.True(_h.Journal.Find(record.Id)!.Held);
        await restarted.RunAsync(_progress, CancellationToken.None);

        var after = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false, null), (after.OriginalKept, after.Held, after.ReplacedSeen));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));

        // And it stays kept at the runs after that, the note having gone.
        await restarted.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
    }

    [Fact]
    public async Task AnOriginalNotedAsKept_IsHeldAndDeleted_WhenAgreedToAfreshAfterARestart()
    {
        var (_, record, asked) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        _h.Journal.Fails = null;
        var restarted = _h.Restarted();

        Assert.Equal(1, restarted.HoldReplaced([asked]).Held);

        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
        _h.Time.Advance(TimeSpan.FromDays(2));
        await restarted.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task AgreeingAfresh_SaysTheOriginalStaysKept_WhenTheNoteCannotBeRemoved()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var (_, record, asked) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        _h.Journal.Fails = null;
        var restarted = _h.Restarted();

        // Lumen's folder lets nothing be removed from it just now.
        var hidden = Path.GetDirectoryName(OptimizeFiles.KeepNote(record))!;
        var mode = File.GetUnixFileMode(hidden);
        File.SetUnixFileMode(hidden, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var answer = restarted.HoldReplaced([asked]);

            Assert.Equal(0, answer.Held);
            Assert.Contains("stays kept", Assert.Single(answer.Problems), StringComparison.Ordinal);
            _h.Time.Advance(TimeSpan.FromDays(2));
            await restarted.RunAsync(_progress, CancellationToken.None);
            Assert.True(File.Exists(record.Original));
        }
        finally
        {
            File.SetUnixFileMode(hidden, mode);
        }
    }

    [Fact]
    public async Task AHeldOriginalPastItsDay_IsNotDeleted_WhileTheHistoryCannotBeWritten()
    {
        // A history that takes no write may have missed a "keep after all" before a restart: so no held original goes.
        var (_, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Journal.Fails = _ => true;

        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        Assert.True(File.Exists(record.Original));
        Assert.True(_h.Journal.Find(record.Id)!.Held);

        _h.Journal.Fails = null;
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
        Assert.NotNull(_h.Journal.Find(record.Id)!.OriginalDeletedAt);
    }

    [Fact]
    public async Task TheDeleteItself_LeavesAnOriginalNotedAsKept()
    {
        // The run reads the note before it gets this far; the delete reads it again, under the files' lock.
        var (_, record, _) = await HeldAsync();
        var held = _h.Journal.Find(record.Id)!;
        Assert.True(OptimizeFiles.NoteKept(held));

        Assert.Contains("kept after all", OptimizeFiles.DeleteOriginal(held, held.ReplacedSeen), StringComparison.Ordinal);
        Assert.True(File.Exists(record.Original));

        Assert.True(OptimizeFiles.ForgetKept(held));
        Assert.Null(OptimizeFiles.DeleteOriginal(held, held.ReplacedSeen));
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task AFileGoneFromTheLibrary_EndsTheAgreement_ThoughTheDayIsOverAndTheHistoryCannotBeWritten()
    {
        // Nothing is deleted while the history takes no write; the file agreed for being gone is still seen then.
        var (ronin, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Time.Advance(TimeSpan.FromDays(2));
        File.Delete(ronin.Path!);
        _h.Journal.Fails = _ => true;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(_h.Journal.Find(record.Id)!.Held);

        // The same file is back and the history writable, Jellyfin having restarted.
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        _h.Journal.Fails = null;
        Assert.True(File.Exists(OptimizeFiles.KeepNote(record)));
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        var after = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false), (after.OriginalKept, after.Held));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
    }

    [Fact]
    public async Task AnOriginalARunKeptAfterAllButCouldNotWrite_StaysKept_AfterJellyfinRestarts()
    {
        var (ronin, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        File.Delete(ronin.Path!);
        _h.Journal.Fails = _ => true;
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(_h.Journal.Find(record.Id)!.Held);

        // The same file is back, the day is over, the record still says held, and nothing is remembered.
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Journal.Fails = null;
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        Assert.Equal((true, false), (_h.Journal.Find(record.Id)!.OriginalKept, _h.Journal.Find(record.Id)!.Held));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Fact]
    public async Task AHistoryThatStopsTakingWritesPartWay_StopsTheDeletesThere()
    {
        var (first, second) = await TwoHeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Time.Advance(TimeSpan.FromDays(2));

        // The write before the first delete is taken; none after it is.
        var writes = 0;
        _h.Journal.Fails = _ => ++writes > 1;
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        Assert.Equal(1, new[] { first, second }.Count(r => File.Exists(r.Original)));

        _h.Journal.Fails = null;
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);
        Assert.DoesNotContain(new[] { first, second }, r => File.Exists(r.Original));
    }

    [Fact]
    public async Task AHistoryThatStartsTakingWritesPartWay_DeletesOnlyFromThere()
    {
        var (first, second) = await TwoHeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Time.Advance(TimeSpan.FromDays(2));

        // The write before the first delete is refused; the ones after it are taken.
        var writes = 0;
        _h.Journal.Fails = _ => ++writes == 1;
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        Assert.Equal(1, new[] { first, second }.Count(r => File.Exists(r.Original)));
        Assert.Equal(1, _h.Journal.All().Count(r => r.Held));
    }

    [Fact]
    public async Task KeepingAfterAll_NamesTheOnesItCouldLeaveNoNoteFor()
    {
        // The first one's note can't be left; the one after it is tried all the same.
        var (first, second) = await TwoHeldAsync();
        Assert.Equal(first.Id, _h.Journal.All().First(r => r.Held).Id);
        _h.Journal.Fails = _ => true;
        Directory.CreateDirectory(OptimizeFiles.KeepNote(first));

        var told = _h.Service.KeepHeld();

        Assert.Contains($"couldn't leave one for {first.Final}, kept only until Jellyfin restarts", told, StringComparison.Ordinal);
        Assert.DoesNotContain(second.Final, told, StringComparison.Ordinal);
        Assert.True(File.Exists(OptimizeFiles.KeepNote(second)));
    }

    [Fact]
    public async Task AgreeingAfresh_KeepsTheOriginal_WhenWhatIsAtTheNotesPathIsNoFileAndCannotBeRemoved()
    {
        var (_, record, asked) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Directory.CreateDirectory(OptimizeFiles.KeepNote(record));
        Assert.Contains("until Jellyfin restarts", _h.Service.KeepHeld(), StringComparison.Ordinal);
        _h.Journal.Fails = null;
        var restarted = _h.Restarted();

        var answer = restarted.HoldReplaced([asked]);

        Assert.Equal(0, answer.Held);
        Assert.Contains("stays kept", Assert.Single(answer.Problems), StringComparison.Ordinal);

        // And kept it stays once what was in the way has gone, Jellyfin having restarted: no agreement was written.
        Directory.Delete(OptimizeFiles.KeepNote(record));
        Assert.False(_h.Journal.Find(record.Id)!.Held);
        _h.Time.Advance(TimeSpan.FromDays(2));
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeepTheHistoryCouldNotTake_IsStillShownAsHeld_SoItCanBePressedAgain(bool noted)
    {
        // The page goes by the history, whether a note was left or not even that: its button stays to press again.
        var (_, record, _) = await HeldAsync();
        _h.Journal.Fails = _ => true;
        if (!noted)
        {
            Directory.CreateDirectory(OptimizeFiles.KeepNote(record));
        }

        Assert.Contains(noted ? "Press this again once this is fixed" : "Try again once this is fixed", _h.Service.KeepHeld(), StringComparison.Ordinal);

        Assert.Equal(1, _h.Service.Status().Totals.OriginalsHeld);
        if (!noted)
        {
            Directory.Delete(OptimizeFiles.KeepNote(record));
        }

        _h.Journal.Fails = null;
        Assert.Null(_h.Service.KeepHeld());
        Assert.Equal(0, _h.Service.Status().Totals.OriginalsHeld);
        Assert.False(_h.Journal.Find(record.Id)!.Held);
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
    }

    [Fact]
    public async Task AgreeingAfresh_SaysHowLongItStaysKept_WhenNeitherTheNoteNorTheHistoryCanBeChanged()
    {
        var (_, record, asked) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Directory.CreateDirectory(OptimizeFiles.KeepNote(record));
        Assert.NotNull(_h.Service.KeepHeld());

        // Jellyfin has restarted since. The fresh agreement is written; taking it back again, the note's path not
        // having come free, is not.
        var restarted = _h.Restarted();
        var writes = 0;
        _h.Journal.Fails = _ => ++writes > 1;
        var answer = restarted.HoldReplaced([asked]);

        Assert.Equal(0, answer.Held);
        Assert.Contains("only until Jellyfin restarts", Assert.Single(answer.Problems), StringComparison.Ordinal);

        // With Jellyfin still running it is kept, whatever was at the note's path having gone.
        Directory.Delete(OptimizeFiles.KeepNote(record));
        _h.Journal.Fails = null;
        _h.Time.Advance(TimeSpan.FromDays(2));
        await restarted.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
        Assert.False(_h.Journal.Find(record.Id)!.Held);
    }

    [Fact]
    public async Task AnUndo_SaysSo_WhenTheHistoryRefusesTheWrite()
    {
        var (ronin, record, _) = await HeldAsync();
        File.Delete(ronin.Path!);
        _h.Journal.Fails = _ => true;
        _h.Journal.Refused = true;

        var (found, problem) = _h.Service.Undo(record.Id);

        Assert.True(found);
        Assert.NotNull(problem);
        Assert.True(File.Exists(record.Original));
    }

    [Fact]
    public async Task AStoredPlaceNoVersionOffers_StopsTheRun_BeforeAnythingIsReplacedOrDeletedForItsAge()
    {
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        var heat = _h.Film("Heat (1995)");
        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30, OptimizeLocation = "moon" };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Contains(OptimizeSettings.UnknownLocation, _h.Service.Status().Message, StringComparison.Ordinal);
        Assert.True(File.Exists(record.Original));
        Assert.Equal((byte)'O', TempLibrary.First(heat.Path!));
        Assert.Single(_h.Tools.Encodes);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("a run is going")]
    [InlineData("cut off")]
    public async Task AnOriginalAnUndoDidNotGetBack_IsNotDeletedForItsAge_ForAWeek(string how)
    {
        if (how == "cut off" && (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess))
        {
            return;
        }

        // Optimized long ago, and "delete after" set: the next run would have deleted it minutes after the Undo failed.
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        _h.Scanner.Files.Clear();
        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        Assert.Equal(1, _h.Service.OriginalsDue(30)!.Count);
        Assert.Null(Assert.Single(_h.Service.Status().Recent).KeptUntil);
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');

        switch (how)
        {
            case "refused":
                Assert.NotNull(_h.Service.Undo(record.Id).Problem);
                break;
            case "a run is going":
                Assert.True(_h.Activity.TryBegin());
                Assert.Contains("Stop the optimizer first", _h.Service.Undo(record.Id).Problem, StringComparison.Ordinal);
                _h.Activity.End(null);
                break;
            default:
                // The run that finishes it can't set the optimized file aside, and closes it with nothing changed.
                TempLibrary.Write(ronin.Path!, 400, (byte)'N');
                _h.Journal.Save(record with { Undoing = true });
                await TempLibrary.WithUnwritable(Path.GetDirectoryName(record.Work)!, () => _h.Service.RunAsync(_progress, CancellationToken.None));
                Assert.False(_h.Journal.Find(record.Id)!.Undoing);
                break;
        }

        // Lumen's own file again, as when an import is rolled back: only its day keeps the original now.
        TempLibrary.Write(ronin.Path!, 400, (byte)'N');
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeFiles.SpareFor, Assert.Single(_h.Service.Status().Recent).KeptUntil);
        Assert.Equal(0, _h.Service.OriginalsDue(30)!.Count);
        _h.Time.Advance(TimeSpan.FromDays(6));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));

        _h.Time.Advance(TimeSpan.FromDays(1));
        Assert.Null(Assert.Single(_h.Service.Status().Recent).KeptUntil);
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedUndo_KeepsTheOriginalFromGoingForItsAge_ThoughTheHistoryCouldNotTakeItDown(bool restarted)
    {
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        _h.Scanner.Files.Clear();
        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        _h.Journal.Fails = _ => true;
        if (!restarted)
        {
            // No note can be left either: only memory has it, until Jellyfin restarts.
            Directory.CreateDirectory(OptimizeFiles.KeepNote(record));
        }

        var told = _h.Service.Undo(record.Id).Problem;

        Assert.Contains(restarted ? "left a note" : "once Jellyfin has restarted", told, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep after all", told, StringComparison.Ordinal);
        if (!restarted)
        {
            Directory.Delete(OptimizeFiles.KeepNote(record));
        }

        // The import is rolled back, and the history can be written again: the next run gives the original its week.
        _h.Journal.Fails = null;
        TempLibrary.Write(ronin.Path!, 400, (byte)'N');
        var service = restarted ? _h.Restarted() : _h.Service;
        await service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeFiles.SpareFor, _h.Journal.Find(record.Id)!.OriginalDueAt);
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));

        _h.Time.Advance(OptimizeFiles.SpareFor);
        await service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task NoOriginalGoesForItsAge_WhileTheHistoryCannotBeWritten()
    {
        // It may not have taken down that this one is to be left alone, and a restart since then forgot it.
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        _h.Scanner.Files.Clear();
        _h.Time.Advance(TimeSpan.FromDays(60));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        _h.Journal.Fails = _ => true;

        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));

        _h.Journal.Fails = null;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task AgreeingToDeleteAnOriginal_AndThenKeepingItAfterAll_DoesNotShortenTheWeekItHad()
    {
        var (_, record, asked) = await HeldAsync();
        Assert.Null(_h.Service.KeepHeld());
        Assert.NotNull(_h.Service.Undo(record.Id).Problem);
        var promised = _h.Journal.Find(record.Id)!.OriginalDueAt!.Value;
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeFiles.SpareFor, promised);

        _h.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, _h.Service.HoldReplaced([asked]).Held);
        Assert.Null(_h.Service.KeepHeld());

        Assert.True(_h.Journal.Find(record.Id)!.OriginalDueAt >= promised);
    }

    [Fact]
    public async Task AFolderForOptimizedFilesThatCannotBeWritten_IsTriedOnce_AndSaidSo()
    {
        var folder = Path.Combine(_h.Library.Base, "Optimized");
        TempLibrary.Write(Path.Combine(folder, OptimizePaths.HiddenFolder), 1);
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeLocation = OptimizeSettings.InFolder, OptimizeFolder = folder };
        _h.Film("Heat (1995)");
        _h.Film("Ronin (1998)");

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Encodes);
        Assert.Empty(_h.Journal.All());
        Assert.Single(_h.Tools.Calls, c => c[^1].StartsWith(_h.Library.Root, StringComparison.Ordinal));
        Assert.StartsWith("0 files optimized, 2 left for next time.", _h.Service.Status().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALibraryFolderThatCannotBeWritten_HoldsUpOnlyItsOwnFiles(bool cannotBeMade)
    {
        if (!cannotBeMade && (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess))
        {
            return;
        }

        // Two films in a library folder Lumen can't write in, bigger and so ahead of the one in the other.
        var closed = Path.Combine(_h.Library.Base, "Closed");
        _h.Host.Folders.Add(closed);
        foreach (var name in new[] { "Ronin (1998)", "Thief (1981)" })
        {
            var film = _h.Film(name, 2000);
            var path = Path.Combine(closed, name, name + ".mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(film.Path!, path);
            _h.Scanner.Files[_h.Scanner.Files.IndexOf(film)] = film with { Path = path };
        }

        var heat = _h.Film("Heat (1995)");
        var hidden = Path.Combine(closed, OptimizePaths.HiddenFolder);
        var work = Path.Combine(hidden, "work");
        if (cannotBeMade)
        {
            TempLibrary.Write(hidden, 1);
            await _h.Service.RunAsync(_progress, CancellationToken.None);
        }
        else
        {
            Directory.CreateDirectory(work);
            await TempLibrary.WithUnwritable(work, () => _h.Service.RunAsync(_progress, CancellationToken.None));
        }

        Assert.Equal((byte)'N', TempLibrary.First(heat.Path!));
        Assert.Single(_h.Tools.Encodes);
        Assert.Equal(heat.Path, Assert.Single(_h.Journal.All()).Source);
        var message = _h.Service.Status().Message;
        Assert.StartsWith("1 file optimized, 2 left for next time.", message, StringComparison.Ordinal);
        Assert.Contains($"can't write to {work}", message, StringComparison.Ordinal);

        // The second wasn't even opened: with a whole library of them that would be read every night.
        Assert.Single(_h.Tools.Calls, c => c[^1].StartsWith(closed, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANoteThatCannotBeLookedFor_CountsAsThere()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var (_, record, _) = await HeldAsync();
        Assert.False(OptimizeFiles.KeptByNote(record));
        var hidden = Path.GetDirectoryName(OptimizeFiles.KeepNote(record))!;
        var mode = File.GetUnixFileMode(hidden);
        File.SetUnixFileMode(hidden, UnixFileMode.None);
        try
        {
            Assert.True(OptimizeFiles.KeptByNote(record));
        }
        finally
        {
            File.SetUnixFileMode(hidden, mode);
        }
    }

    [Fact]
    public async Task ANote_IsNotRemovedThroughALumenFolderThatBecameALink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (_, record, _) = await HeldAsync();
        Assert.True(OptimizeFiles.NoteKept(record));
        var hidden = Path.GetDirectoryName(OptimizeFiles.KeepNote(record))!;
        var elsewhere = hidden + "-elsewhere";
        Directory.Move(hidden, elsewhere);
        Directory.CreateSymbolicLink(hidden, elsewhere);

        Assert.False(OptimizeFiles.ForgetKept(record));

        Assert.True(File.Exists(Path.Combine(elsewhere, Path.GetFileName(OptimizeFiles.KeepNote(record)))));
    }

    [Fact]
    public async Task AnUndo_TakesTheNoteAwayWithTheAgreement()
    {
        var (ronin, record, _) = await HeldAsync();
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        _h.Journal.Fails = null;
        Assert.True(File.Exists(OptimizeFiles.KeepNote(record)));
        File.Delete(ronin.Path!);
        TempLibrary.Artwork(ronin.Path!);

        Assert.Null(_h.Service.Undo(record.Id).Problem);

        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
        Assert.Equal((byte)'O', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task ANote_GoesWithTheAgreement_WhenARunFindsTheOriginalGone()
    {
        var (_, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        _h.Journal.Fails = null;
        File.Delete(record.Original!);

        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        Assert.False(_h.Journal.Find(record.Id)!.OriginalKept);
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANote_OutlastsARunAfterARestartThatStillCannotWriteTheHistory(bool refused)
    {
        var (_, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        _h.Journal.Refused = refused;
        Assert.Contains("left a note", _h.Service.KeepHeld(), StringComparison.Ordinal);
        _h.Time.Advance(TimeSpan.FromDays(2));

        // The run ends as any other does, whichever way the history refuses the write.
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);

        Assert.True(File.Exists(OptimizeFiles.KeepNote(record)));
        Assert.True(File.Exists(record.Original));

        _h.Journal.Fails = null;
        await _h.Restarted().RunAsync(_progress, CancellationToken.None);
        Assert.Equal((true, false), (_h.Journal.Find(record.Id)!.OriginalKept, _h.Journal.Find(record.Id)!.Held));
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
    }

    [Fact]
    public async Task KeepingAfterAllAgain_OnceTheHistoryTakesIt_TakesTheNoteAway()
    {
        var (_, record, _) = await HeldAsync();
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        _h.Journal.Fails = null;

        Assert.Null(_h.Restarted().KeepHeld());

        Assert.False(_h.Journal.Find(record.Id)!.Held);
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
    }

    [Fact]
    public async Task AgreeingAfresh_ThatCannotBeWritten_LeavesTheNoteAndTheOriginal()
    {
        var (_, record, asked) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        var restarted = _h.Restarted();

        var answer = restarted.HoldReplaced([asked]);

        Assert.Equal(0, answer.Held);
        Assert.True(File.Exists(OptimizeFiles.KeepNote(record)));
        _h.Journal.Fails = null;
        _h.Time.Advance(TimeSpan.FromDays(2));
        await restarted.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
    }

    [Fact]
    public async Task ANote_IsNotLeftThroughALumenFolderThatBecameALink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (_, record, _) = await HeldAsync();
        var hidden = Path.GetDirectoryName(OptimizeFiles.KeepNote(record))!;
        var elsewhere = hidden + "-elsewhere";
        Directory.Move(hidden, elsewhere);
        Directory.CreateSymbolicLink(hidden, elsewhere);

        Assert.False(OptimizeFiles.NoteKept(record));

        Assert.False(File.Exists(Path.Combine(elsewhere, Path.GetFileName(OptimizeFiles.KeepNote(record)))));
    }

    [Fact]
    public async Task ANote_IsNotWrittenThroughALinkPutAtItsPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (_, record, _) = await HeldAsync();
        var elsewhere = Path.Combine(Path.GetDirectoryName(OptimizeFiles.KeepNote(record))!, "elsewhere");
        File.CreateSymbolicLink(OptimizeFiles.KeepNote(record), elsewhere);

        Assert.False(OptimizeFiles.NoteKept(record));

        Assert.False(File.Exists(elsewhere));
    }

    [Fact]
    public async Task ANote_IsOnlyLeftUnderAnIdOfLumensOwn()
    {
        var (_, record, _) = await HeldAsync();

        // Ids come from the history file: one that isn't as Lumen makes them isn't put into a file's name.
        var foreign = record with { Id = "not-one-of-lumens" };

        Assert.False(OptimizeFiles.NoteKept(foreign));

        Assert.False(OptimizeFiles.KeptByNote(foreign));
        Assert.False(File.Exists(OptimizeFiles.KeepNote(foreign)));
        Assert.True(OptimizeFiles.NoteKept(record));
        Assert.True(OptimizeFiles.KeptByNote(record));
    }

    [Fact]
    public async Task AnOriginalARunKeptAfterAllButCouldNotWrite_IsNotDeletedWhenTheFileItWasAgreedForComesBack()
    {
        var (ronin, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        File.Delete(ronin.Path!);
        _h.Journal.Fails = _ => true;
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(_h.Journal.Find(record.Id)!.Held);

        // The same file is back, the day is over, and the record still says held.
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        _h.Time.Advance(TimeSpan.FromDays(2));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));

        _h.Journal.Fails = null;
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((true, false), (_h.Journal.Find(record.Id)!.OriginalKept, _h.Journal.Find(record.Id)!.Held));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Fact]
    public async Task KeepingAfterAll_SaysItCouldNot_WhenTheHistoryCannotBeRead()
    {
        var (_, record, _) = await HeldAsync();
        _h.Journal.Unusable = true;

        Assert.Contains("history", _h.Service.KeepHeld(), StringComparison.Ordinal);

        _h.Journal.Unusable = false;
        Assert.True(_h.Journal.Find(record.Id)!.Held);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndoOfAHeldOriginalThatWasCutOff_TakesTheAgreementBack_HoweverItEnds(bool closedByTheNextRun)
    {
        // The library's file had gone, so Undo began; the move back failed, and the Undo was closed with the original
        // still aside: at once, or (only its start having been written) by the next run, where the move failed again.
        // The file the admin agreed for then returns. The old agreement stays off.
        var (ronin, record, _) = await HeldAsync();
        File.Delete(ronin.Path!);
        TempLibrary.Artwork(ronin.Path!);
        _h.Scanner.Files.Clear();
        OptimizeFiles.MoveForTests.Value = (_, _) => throw new IOException("The network path was not found.");
        try
        {
            var saves = 0;
            _h.Journal.Fails = _ => closedByTheNextRun && saves++ > 0;
            Assert.NotNull(_h.Service.Undo(record.Id).Problem);
            _h.Journal.Fails = null;
            Assert.Equal((closedByTheNextRun, null), (_h.Journal.Find(record.Id)!.Undoing, _h.Journal.Find(record.Id)!.ReplacedSeen));
            if (closedByTheNextRun)
            {
                await _h.Service.RunAsync(_progress, CancellationToken.None);
            }
        }
        finally
        {
            OptimizeFiles.MoveForTests.Value = null;
            _h.Journal.Fails = null;
        }

        Assert.Equal((false, OptimizeState.Done), (_h.Journal.Find(record.Id)!.Undoing, _h.Journal.Find(record.Id)!.State));
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        _h.Time.Advance(TimeSpan.FromDays(2));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var closed = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false), (closed.OriginalKept, closed.Held));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task AgreeingAgainAfterAKeepThatCouldNotBeWritten_HoldsTheOriginalAfreshForItsOwnDay()
    {
        var (_, record, asked) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        _h.Journal.Fails = null;
        _h.Time.Advance(TimeSpan.FromHours(6));

        Assert.Equal(1, _h.Service.HoldReplaced([asked]).Held);

        var due = _h.Time.GetUtcNow() + OptimizeService.HoldFor;
        Assert.Equal((1, due), (_h.Service.Status().Totals.OriginalsHeld, _h.Service.Status().Totals.OriginalsHeldUntil));
        _h.Time.Advance(TimeSpan.FromHours(20));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));
        _h.Time.Advance(TimeSpan.FromHours(5));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task AHeldOriginalThatWasOutOfReachForAWhile_IsStillNotDeletedByAge_UntilAWeekAfterItIsBack()
    {
        // Out of reach at one run, so its agreement is dropped; back at the next, with the import rolled back to
        // Lumen's own file and the original old enough for "delete after". Nobody could undo it meanwhile, so it stays
        // a week from when it's back.
        var (ronin, record, _) = await HeldAsync();
        var old = _h.Journal.Find(record.Id)!;
        _h.Journal.Save(old with { At = old.At.AddDays(-60) });
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        _h.Scanner.Files.Clear();
        var away = record.Original + ".offline";
        File.Move(record.Original!, away);
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.NotNull(_h.Journal.Find(record.Id)!.OriginalDeletedAt);

        File.Move(away, record.Original!);
        TempLibrary.Write(ronin.Path!, 400, (byte)'N');
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((true, false), (_h.Journal.Find(record.Id)!.OriginalKept, _h.Journal.Find(record.Id)!.Held));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));

        _h.Time.Advance(TimeSpan.FromDays(6));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.True(File.Exists(record.Original));

        _h.Time.Advance(TimeSpan.FromDays(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
    }

    [Fact]
    public async Task OriginalsAgreedToAtDifferentTimes_EachGoAfterTheirOwnDay_AndTheEarliestIsWhatThePageIsTold()
    {
        var (_, first, _) = await HeldAsync();
        var heat = _h.Film("Heat (1995)");
        _h.Scanner.Files.Clear();
        _h.Scanner.Files.Add(heat);
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var second = _h.Journal.All().Single(r => r.Source == heat.Path);
        TempLibrary.Write(heat.Path!, 700, (byte)'U');
        var firstDue = _h.Time.GetUtcNow() + OptimizeService.HoldFor;
        _h.Time.Advance(TimeSpan.FromHours(6));
        Assert.Equal(1, _h.Service.HoldReplaced([Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!)]).Held);

        Assert.Equal((2, firstDue), (_h.Service.Status().Totals.OriginalsHeld, _h.Service.Status().Totals.OriginalsHeldUntil));

        _h.Time.Advance(TimeSpan.FromHours(19));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.False(File.Exists(first.Original));
        Assert.True(File.Exists(second.Original));
        Assert.Equal((1, firstDue.AddHours(6)), (_h.Service.Status().Totals.OriginalsHeld, _h.Service.Status().Totals.OriginalsHeldUntil));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunThatWasStopped_DeletesNoHeldOriginal(bool optimizerOn)
    {
        var (_, record, _) = await HeldAsync();
        _h.Scanner.Files.Clear();
        _h.Config = new PluginConfiguration { OptimizeEnabled = optimizerOn };
        _h.Time.Advance(TimeSpan.FromDays(2));
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        try
        {
            await _h.Service.RunAsync(_progress, stopped.Token);
        }
        catch (OperationCanceledException)
        {
            // An enabled run says it was stopped; either way nothing may be deleted.
        }

        Assert.True(File.Exists(record.Original));
        Assert.True(_h.Journal.Find(record.Id)!.Held);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeldOriginalKeptAfterAll_IsNotDeletedByAgeEither_ForAWeek(bool keptByTheAdmin)
    {
        // The import was rolled back to Lumen's own optimized file inside the day: the hold is off (taken back by
        // the admin, or by the run that saw it), and the original is old enough for "delete after". It stays a week all
        // the same, at every run, as after a failed Undo.
        var (ronin, record, _) = await HeldAsync();
        if (keptByTheAdmin)
        {
            Assert.Null(_h.Service.KeepHeld());
        }

        TempLibrary.Write(ronin.Path!, 400, (byte)'N');
        Assert.Equal(record.OptimizedPrint, OptimizeFiles.Print(ronin.Path!));
        var old = _h.Journal.Find(record.Id)!;
        _h.Journal.Save(old with { At = old.At.AddDays(-60) });
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        _h.Scanner.Files.Clear();

        foreach (var hours in new[] { 1, 1, (6 * 24) + 21 })
        {
            _h.Time.Advance(TimeSpan.FromHours(hours));
            await _h.Service.RunAsync(_progress, CancellationToken.None);

            Assert.True(File.Exists(record.Original));
            Assert.Equal((true, false), (_h.Journal.Find(record.Id)!.OriginalKept, _h.Journal.Find(record.Id)!.Held));
        }

        // Past the week it's an original like any other, and the admin's own "delete after" applies.
        _h.Time.Advance(TimeSpan.FromHours(2));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(record.Original));
        Assert.NotNull(_h.Journal.Find(record.Id)!.OriginalDeletedAt);
    }

    [Fact]
    public async Task AHeldOriginal_IsStillDeletedAtItsTime_WithTheOptimizerTurnedOff()
    {
        var (ronin, record, _) = await HeldAsync();
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };

        _h.Time.Advance(OptimizeService.HoldFor);
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.False(File.Exists(record.Original));
        Assert.NotNull(_h.Journal.Find(record.Id)!.OriginalDeletedAt);
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task UndoOfAHeldOriginal_ThatIsRefused_StillTakesBackTheAgreementToDeleteIt()
    {
        // The file that replaced Lumen's is still in the library, so the original can't go back over it. Asking for
        // it back is still no way of saying "delete it tomorrow".
        var (ronin, record, _) = await HeldAsync();

        var (found, problem) = _h.Service.Undo(record.Id);

        Assert.True(found);
        Assert.Contains("no longer the one Lumen wrote", problem, StringComparison.Ordinal);
        Assert.Contains("no longer held to be deleted", problem, StringComparison.Ordinal);
        var kept = _h.Journal.Find(record.Id)!;
        Assert.Equal((true, false, null), (kept.OriginalKept, kept.Held, kept.ReplacedSeen));
        Assert.Equal(0, _h.Service.Status().Totals.OriginalsHeld);

        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
    }

    [Fact]
    public async Task UndoOfAHeldOriginal_FoundAlreadyBack_KeepsIt_ThoughTheHistoryCannotTakeThatDown()
    {
        // The original put back by hand over the file that replaced it, and Undo pressed to have that on record: the
        // history can't be written, and so still holds the agreement to delete. Later the original is moved aside
        // again and the file the admin agreed for returns.
        var (ronin, record, _) = await HeldAsync();
        var replacement = File.ReadAllBytes(ronin.Path!);
        File.Move(record.Original!, ronin.Path!, true);
        _h.Journal.Fails = _ => true;

        var (_, problem) = _h.Service.Undo(record.Id);

        Assert.Contains("couldn't update its history", problem, StringComparison.Ordinal);
        Assert.Contains("left a note", problem, StringComparison.Ordinal);
        _h.Journal.Fails = null;
        Assert.True(_h.Journal.Find(record.Id)!.Held);
        File.Move(ronin.Path!, record.Original!);
        File.WriteAllBytes(ronin.Path!, replacement);

        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoOfAHeldOriginal_ThatIsRefused_KeepsIt_ThoughTheHistoryCannotTakeThatDown(bool noted)
    {
        var (_, record, _) = await HeldAsync();
        _h.Journal.Fails = _ => true;
        if (!noted)
        {
            // Something that isn't a file at the note's path, which a note can't be written over.
            Directory.CreateDirectory(Path.Combine(OptimizeFiles.KeepNote(record), "in the way"));
        }

        var (_, problem) = _h.Service.Undo(record.Id);

        Assert.Contains("no longer the one Lumen wrote", problem, StringComparison.Ordinal);
        Assert.Contains(noted ? "left a note" : "only until Jellyfin restarts", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("no longer held", problem, StringComparison.Ordinal);
        Assert.True(OptimizeFiles.KeptByNote(record));
        if (!noted)
        {
            // With nothing at the note's path any more, only this Jellyfin's memory keeps it.
            Directory.Delete(OptimizeFiles.KeepNote(record), true);
            Assert.False(OptimizeFiles.KeptByNote(record));
        }

        // Past its day, the history taking writes again: not deleted, by this Jellyfin or (with a note) the next.
        _h.Journal.Fails = null;
        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await (noted ? _h.Restarted() : _h.Service).RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.False(_h.Journal.Find(record.Id)!.Held);
    }

    [Fact]
    public async Task UndoOfAHeldOriginal_RefusedWhileTheOriginalIsOutOfReach_StillTakesTheAgreementBackOnRecord()
    {
        // Out of reach for a moment, the original reads as gone; the history still says it's held, and would be acted
        // on once it's back.
        var (_, record, _) = await HeldAsync();
        var away = Path.Combine(_h.Library.Base, "away.mkv");
        File.Move(record.Original!, away);

        var (found, problem) = _h.Service.Undo(record.Id);

        Assert.True(found);
        Assert.NotNull(problem);
        var onRecord = _h.Journal.Find(record.Id)!;
        Assert.Equal((null, null), (onRecord.ReplacedSeen, onRecord.OriginalDeletedAt));

        File.Move(away, record.Original!);
        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Fact]
    public async Task UndoOfAHeldOriginal_RefusedBecauseARunIsGoing_StillTakesTheAgreementBack()
    {
        var (ronin, record, _) = await HeldAsync();
        Assert.True(_h.Activity.TryBegin());

        var (_, problem) = _h.Service.Undo(record.Id);

        Assert.Contains("Stop the optimizer first", problem, StringComparison.Ordinal);
        Assert.Contains("no longer held to be deleted", problem, StringComparison.Ordinal);
        Assert.False(_h.Journal.Find(record.Id)!.Held);
        Assert.Equal((byte)'U', TempLibrary.First(ronin.Path!));
        _h.Activity.End(null);

        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Fact]
    public async Task AnUndoPressedWhileOriginalsAreBeingDeletedForTheirAge_KeepsItsOwn()
    {
        _h.Film("Heat (1995)");
        _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var records = _h.Journal.All();
        _h.Time.Advance(TimeSpan.FromDays(40));
        var settings = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = 30 };
        Press<(bool Found, string? Problem)>? undo = null;
        string? wanted = null;
        _h.ConfigStore.Current.Returns(_ =>
        {
            // Asked before each delete: the first has gone, and the second is next.
            if (undo is null && records.SingleOrDefault(r => !File.Exists(r.Original)) is { } gone)
            {
                wanted = records.Single(r => r.Id != gone.Id).Id;
                undo = new(() => _h.Service.Undo(wanted));
            }

            return settings;
        });

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        // Refused while the run goes on, or done just after it: the original is there either way.
        Assert.True(undo!.Answer().Found);
        var kept = records.Single(r => r.Id == wanted);
        Assert.Equal((byte)'O', TempLibrary.First(File.Exists(kept.Original) ? kept.Original! : kept.Source));
        Assert.Null(_h.Journal.Find(kept.Id)!.OriginalDeletedAt);

        // Nor does the next run take it, now that nobody is asking.
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((byte)'O', TempLibrary.First(File.Exists(kept.Original) ? kept.Original! : kept.Source));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AHeldOriginalAskedForWhileAnotherIsBeingDeleted_IsKept(bool byUndo, bool optimizerOn)
    {
        var (first, second) = await TwoHeldAsync();
        OptimizeRecord[] held = [first, second];
        _h.Time.Advance(OptimizeService.HoldFor + TimeSpan.FromHours(1));
        _h.Scanner.Files.Clear();
        _h.Config = new PluginConfiguration { OptimizeEnabled = optimizerOn, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = optimizerOn ? 1 : 0 };
        Press<string?>? press = null;
        OptimizeRecord? wanted = null;
        _h.Journal.Fails = record =>
        {
            // Written before each delete.
            if (press is null && held.Any(r => !File.Exists(r.Original)))
            {
                // Well into the run: the days it's then left alone count from the press, not from when the run began.
                _h.Time.Advance(TimeSpan.FromMinutes(30));
                wanted = record;
                press = new(() => byUndo ? _h.Service.Undo(record.Id).Problem : _h.Service.KeepHeld());
            }

            return false;
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var answer = press!.Answer();
        Assert.Equal((byte)'O', TempLibrary.First(wanted!.Original!));
        var after = _h.Journal.Find(wanted.Id)!;
        Assert.Equal((false, null), (after.Held, after.OriginalDeletedAt));
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeFiles.SpareFor, after.OriginalDueAt);

        // Undo can't put it back over the file that's there now, and says what it did do.
        if (byUndo)
        {
            Assert.EndsWith("Lumen won't delete it by itself for now.", answer, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(answer);
        }

        // The press is over, so it stands in the way of nothing agreed to later.
        var asked = Assert.Single(_h.Service.DeleteOriginals(wanted.Id)!.Replaced!);
        Assert.Equal(1, _h.Service.HoldReplaced([asked]).Held);
        _h.Time.Advance(OptimizeService.HoldFor + TimeSpan.FromHours(1));
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.False(File.Exists(wanted.Original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeldOriginalAskedForWhileAnotherIsBeingDeleted_IsKept_ThoughThePressIsNeverCarriedOut(bool byUndo)
    {
        // As when Jellyfin stops with the press still waiting: the run has already put on record that it's kept.
        var (first, second) = await TwoHeldAsync();
        OptimizeRecord[] held = [first, second];
        _h.Time.Advance(OptimizeService.HoldFor + TimeSpan.FromHours(1));
        _h.Scanner.Files.Clear();
        Press<bool>? press = null;
        OptimizeRecord? wanted = null;
        using var pressing = new ThreadLocal<bool>();
        _h.Journal.Fails = record =>
        {
            if (pressing.Value)
            {
                throw new OperationCanceledException();
            }

            if (press is null && held.Any(r => !File.Exists(r.Original)))
            {
                wanted = record;
                press = new(() =>
                {
                    pressing.Value = true;
                    try
                    {
                        _ = byUndo ? _h.Service.Undo(record.Id).Problem : _h.Service.KeepHeld();
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    return true;
                });
            }

            return false;
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        press!.Answer();
        Assert.Equal((byte)'O', TempLibrary.First(wanted!.Original!));
        var after = _h.Journal.Find(wanted.Id)!;
        Assert.Equal((false, null), (after.Held, after.OriginalDeletedAt));
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeFiles.SpareFor, after.OriginalDueAt);
    }

    [Theory]
    [InlineData("age")]
    [InlineData("held")]
    [InlineData("held, by keeping them all")]
    [InlineData("asked")]
    public async Task AnOriginalAskedForWhileItIsBeingChecked_IsKept(string deletedFor)
    {
        // Reading the two files comes before the delete, and takes a while on a disk that was asleep.
        OptimizeRecord record;
        if (deletedFor.StartsWith("held", StringComparison.Ordinal))
        {
            (_, record, _) = await HeldAsync();
            _h.Time.Advance(OptimizeService.HoldFor + TimeSpan.FromHours(1));
        }
        else
        {
            _h.Film();
            await _h.Service.RunAsync(_progress, CancellationToken.None);
            record = _h.Journal.All().Single();
            _h.Time.Advance(TimeSpan.FromDays(40));
        }

        _h.Scanner.Files.Clear();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = deletedFor == "age" ? 30 : 0 };

        // A run writes the record just before; the library's file is the last one read.
        var next = deletedFor == "asked";
        Press<string?>? press = null;
        _h.Journal.Fails = _ =>
        {
            next = true;
            return false;
        };
        OptimizeFiles.PrintedForTests.Value = path =>
        {
            if (next && press is null && path == record.Final)
            {
                press = new(() => deletedFor == "held, by keeping them all" ? _h.Service.KeepHeld() : _h.Service.Undo(record.Id).Problem);
            }
        };

        OptimizeDeletedDto? deleted = null;
        try
        {
            if (deletedFor == "asked")
            {
                deleted = _h.Service.DeleteOriginals(null);
            }
            else
            {
                await _h.Service.RunAsync(_progress, CancellationToken.None);
            }
        }
        finally
        {
            OptimizeFiles.PrintedForTests.Value = null;
        }

        press!.Answer();
        Assert.Equal((byte)'O', TempLibrary.First(File.Exists(record.Original) ? record.Original! : record.Source));
        var after = _h.Journal.Find(record.Id)!;
        Assert.Equal((false, null), (after.Held, after.OriginalDeletedAt));
        if (deleted is not null)
        {
            Assert.Equal(0, deleted.Deleted);
            Assert.Contains("asked for just now", Assert.Single(deleted.Problems), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DeletingOriginals_DoesNotAskAboutAReplacedFilesOriginal_WhileUndoWaitsForIt()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        TempLibrary.Write(film.Path!, 700, (byte)'U');
        Press<(bool Found, string? Problem)> undo;
        OptimizeDeletedDto deleted;
        lock (OptimizeFiles.Gate)
        {
            undo = new(() => _h.Service.Undo(record.Id));
            deleted = _h.Service.DeleteOriginals(null)!;
        }

        undo.Answer();
        Assert.Equal((0, 0), (deleted.Deleted, deleted.Replaced!.Count));
        Assert.Single(deleted.Problems);

        // Answered, it's asked about like any other.
        Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!);
    }

    [Fact]
    public async Task DeletingOriginals_DoesNotAskAboutAReplacedFilesOriginal_HoweverLateItIsAskedFor()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        TempLibrary.Write(film.Path!, 700, (byte)'U');

        // The kept original is the last thing read before it would be asked about.
        Press<(bool Found, string? Problem)>? undo = null;
        var reads = 0;
        OptimizeFiles.PrintedForTests.Value = path => reads += path == record.Original ? 1 : 0;
        OptimizeDeletedDto deleted;
        try
        {
            Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!);
            var last = reads;
            reads = 0;
            OptimizeFiles.PrintedForTests.Value = path =>
            {
                if (path == record.Original && ++reads == last)
                {
                    undo = new(() => _h.Service.Undo(record.Id));
                }
            };
            deleted = _h.Service.DeleteOriginals(null)!;
        }
        finally
        {
            OptimizeFiles.PrintedForTests.Value = null;
        }

        undo!.Answer();
        Assert.Equal((0, 0), (deleted.Deleted, deleted.Replaced!.Count));
        Assert.Contains("asked for just now", Assert.Single(deleted.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUndoThatWaitsForTheHistory_StillKeepsItsOriginal()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        using var pressing = new ThreadLocal<bool>();
        using var written = new ManualResetEventSlim();
        _h.Journal.Finding = () =>
        {
            if (pressing.Value)
            {
                written.Wait(TimeSpan.FromSeconds(30));
            }
        };
        Press<(bool Found, string? Problem)> undo;
        lock (OptimizeFiles.Gate)
        {
            undo = new(() =>
            {
                pressing.Value = true;
                return _h.Service.Undo(record.Id);
            });
            Assert.Equal(0, _h.Service.DeleteOriginals(null)!.Deleted);
        }

        written.Set();
        Assert.Equal((true, null), undo.Answer());
        Assert.Equal((byte)'O', TempLibrary.First(record.Source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUndoOfAnOriginalJustDeleted_DoesNotSayItIsKept(bool optimizerOn)
    {
        var (first, second) = await TwoHeldAsync();
        _h.Time.Advance(OptimizeService.HoldFor + TimeSpan.FromHours(1));
        _h.Scanner.Files.Clear();
        _h.Config = new PluginConfiguration { OptimizeEnabled = optimizerOn, OptimizeLibraries = OptimizeTestData.Chosen };
        Press<(bool Found, string? Problem)>? undo = null;
        OptimizeRecord? gone = null;
        _h.Journal.Fails = _ =>
        {
            // Deleted, and not yet on record as such: the history is written once for them all.
            if (undo is null && new[] { first, second }.SingleOrDefault(r => !File.Exists(r.Original)) is { } deleted)
            {
                gone = deleted;
                undo = new(() => _h.Service.Undo(deleted.Id));
            }

            return false;
        };

        // With nothing to optimize the run could be over before the waiting Undo gets its turn.
        _h.Scanner.Scanning = () => undo?.Answer();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var (found, problem) = undo!.Answer();
        Assert.True(found);
        Assert.Contains(optimizerOn ? "already been deleted" : "nothing was touched", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("no longer held", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("won't delete", problem, StringComparison.Ordinal);
        var after = _h.Journal.Find(gone!.Id)!;
        Assert.NotNull(after.OriginalDeletedAt);
        Assert.Null(after.OriginalDueAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOriginalKeptForAPress_IsOnRecord_BeforeTheNextIsDeleted(bool held)
    {
        // Jellyfin may be killed at any point of a long delete.
        if (held)
        {
            await TwoHeldAsync();
        }
        else
        {
            _h.Film("Heat (1995)");
            _h.Film("Ronin (1998)");
            await _h.Service.RunAsync(_progress, CancellationToken.None);
        }

        _h.Time.Advance(TimeSpan.FromDays(40));
        _h.Scanner.Files.Clear();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeOriginalsDays = held ? 0 : 30 };
        Press<(bool Found, string? Problem)>? undo = null;
        OptimizeRecord? wanted = null;
        OptimizeRecord? then = null;
        _h.Journal.Fails = record =>
        {
            if (undo is null)
            {
                wanted = record;
                undo = new(() => _h.Service.Undo(record.Id));
            }
            else if (record.Id != wanted!.Id)
            {
                // The write before the other one is deleted.
                then ??= _h.Journal.Find(wanted.Id);
            }

            return false;
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        undo!.Answer();
        Assert.False(then!.Held);
        Assert.Equal(_h.Time.GetUtcNow() + OptimizeFiles.SpareFor, then.OriginalDueAt);
    }

    [Fact]
    public async Task UndoPressedTwice_StillCounts_OnceTheFirstPressIsAnswered()
    {
        _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        Press<(bool Found, string? Problem)> second;
        lock (OptimizeFiles.Gate)
        {
            second = new(() => _h.Service.Undo(record.Id));
            Assert.True(_h.Activity.TryBegin());
            Assert.Contains("Stop the optimizer first", _h.Service.Undo(record.Id).Problem, StringComparison.Ordinal);
            _h.Activity.End(null);

            // Deleting on request doesn't go by the days a refused Undo gives an original: only the press still waiting
            // keeps it.
            Assert.Equal(0, _h.Service.DeleteOriginals(null)!.Deleted);
        }

        Assert.Equal((true, null), second.Answer());
        Assert.Equal((byte)'O', TempLibrary.First(record.Source));
    }

    [Fact]
    public async Task Undo_PutsTheOriginalBack_WhenTheTitleWasDeletedFromTheLibrary_FolderAndAll()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        Directory.Delete(Path.GetDirectoryName(film.Path!)!, true);
        Assert.Contains("Undo puts the original back", Assert.Single(_h.Service.DeleteOriginals(null)!.Problems), StringComparison.Ordinal);

        Assert.Equal((true, null), _h.Service.Undo(record.Id));

        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Undone, _h.Journal.Find(record.Id)!.State);
    }

    [Fact]
    public async Task UndoOfAHeldOriginal_ThatIsRefused_TakesAwayANoteAnEarlierKeepLeft_OnceTheHistorySaysIt()
    {
        var (_, record, _) = await HeldAsync();
        _h.Journal.Fails = _ => true;
        Assert.NotNull(_h.Service.KeepHeld());
        Assert.True(File.Exists(OptimizeFiles.KeepNote(record)));
        _h.Journal.Fails = null;

        var (_, problem) = _h.Service.Undo(record.Id);

        Assert.Contains("no longer held to be deleted", problem, StringComparison.Ordinal);
        Assert.False(File.Exists(OptimizeFiles.KeepNote(record)));
        Assert.False(_h.Journal.Find(record.Id)!.Held);
    }

    [Fact]
    public async Task UndoOfAHeldOriginal_WhoseLibraryFileHasGone_PutsItBackAtOnce_AndNothingIsDeletedLater()
    {
        var (ronin, record, _) = await HeldAsync();
        File.Delete(ronin.Path!);
        TempLibrary.Artwork(ronin.Path!);

        Assert.Equal((true, null), _h.Service.Undo(record.Id));

        var undone = _h.Journal.Find(record.Id)!;
        Assert.Equal((OptimizeState.Undone, null, null), (undone.State, undone.OriginalDueAt, undone.ReplacedSeen));
        _h.Time.Advance(TimeSpan.FromDays(2));
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Equal((byte)'O', TempLibrary.First(ronin.Path!));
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
        var late = _h.Service.HoldReplaced([asked]);
        Assert.Equal(0, late.Held);
        Assert.Contains("changed again", Assert.Single(late.Problems), StringComparison.Ordinal);

        // An answer made up without the question: no fingerprint, or one of no file there.
        Assert.Equal(0, _h.Service.HoldReplaced([asked with { Seen = string.Empty }]).Held);
        Assert.Equal(0, _h.Service.HoldReplaced([asked with { Seen = "0000" }]).Held);
        Assert.Equal(0, _h.Service.HoldReplaced([asked with { Id = "no-such-result" }]).Held);
        Assert.False(_h.Journal.Find(record.Id)!.Held);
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
        var agreed = _h.Service.HoldReplaced(records.Select(r => new OptimizeReplacedDto(r.Id, r.Name, r.SourceSize, inPlace)).ToList());

        Assert.Equal((0, 0), (agreed.Deleted, agreed.Held));
        Assert.Equal(2, agreed.Problems.Count);
        Assert.DoesNotContain(_h.Journal.All(), r => r.Held);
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

        // Only those named are held to be deleted; the rest are asked about the next time.
        Assert.Equal(OptimizeService.ReplacedPerQuestion, _h.Service.HoldReplaced(first.Replaced).Held);
        Assert.Equal((films.Count, OptimizeService.ReplacedPerQuestion), (_h.Service.Status().Totals.OriginalsKept, _h.Service.Status().Totals.OriginalsHeld));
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
    public async Task ThePreview_GoesByTheLibrariesAsked_OrTheSavedOnes_AndByAllWhenNoneIsChosen()
    {
        _h.Scanner.Files.Add(OptimizeTestData.File("Heat (1995)", path: _h.Library.Film(1000)));
        _h.Scanner.Files.Add(OptimizeTestData.File("Ronin (1998)", path: _h.Library.Film(1000, "Ronin (1998)")));
        _h.Scanner.Files.Add(OptimizeTestData.File("The Wire S01E01", path: _h.Library.Film(1000, "The Wire S01E01"), library: OptimizeTestData.Shows));
        var controller = Controller(Substitute.For<ITaskManager>());
        static (int Files, int Elsewhere) Of(OptimizePreviewStatusDto status) =>
            (status.Preview!.Candidates.Files, status.Preview.Skipped.SingleOrDefault(s => s.Reason == "OtherLibrary")?.Files ?? 0);

        // The saved choice (the harness's: Movies, with two of the three files) when the page names none of its own.
        Assert.Equal((2, 1), Of((await controller.Preview(null, null, null, null, null, CancellationToken.None)).Value!));

        // What the page shows before it's saved; what isn't an id names no library.
        Assert.Equal((1, 2), Of((await controller.Preview(null, OptimizeTestData.Shows.ToString("N"), null, null, null, CancellationToken.None)).Value!));
        Assert.Equal((3, 0), Of((await controller.Preview(null, $"{OptimizeTestData.Shows:D}, {OptimizeTestData.Movies:N},junk", null, null, null, CancellationToken.None)).Value!));

        // No library turned on is said in a word: an empty value reaches here as an absent one, which means the saved ones.
        Assert.Equal((3, 0), Of((await controller.Preview(null, "none", null, null, null, CancellationToken.None)).Value!));
    }

    [Fact]
    public async Task ThePreview_GoesByTheQualityAsked_OrTheSavedOne()
    {
        _h.Scanner.Files.Add(OptimizeTestData.File("Heat (1995)", path: _h.Library.Film(1000)));
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeQuality = OptimizeSettings.Highest };
        var controller = Controller(Substitute.For<ITaskManager>());
        async Task<long> Estimated(string? quality) => (await controller.Preview(null, null, quality, null, null, CancellationToken.None)).Value!.Preview!.Candidates.EstimatedSize;

        var saved = await Estimated(null);

        Assert.Equal(await Estimated(OptimizeSettings.Highest), saved);
        Assert.True(await Estimated(OptimizeSettings.Standard) < saved);
        Assert.IsType<BadRequestObjectResult>((await controller.Preview(null, null, "perfect", null, null, CancellationToken.None)).Result);

        // What Lumen already tried counts by the quality asked for too.
        var film = _h.Scanner.Files.Single();
        _h.Journal.Save(new OptimizeRecord("j", film.ItemId, film.Name, film.Path!, film.Path!, null, "w", film.Size!.Value, 0, "h264", "hevc", "libx265", OptimizeState.NoSaving, "bigger", TestData.Now, Quality: OptimizeSettings.Higher));
        Assert.Equal(0, await Estimated(null));
        Assert.NotEqual(0, await Estimated(OptimizeSettings.Standard));
    }

    [Fact]
    public async Task ThePreview_GoesByTheDataRatesAsked_OrTheSavedOnes()
    {
        // The film's video runs at about 12.7 Mbps.
        _h.Scanner.Files.Add(OptimizeTestData.File("Heat (1995)", path: _h.Library.Film(1000)));
        var controller = Controller(Substitute.For<ITaskManager>());
        async Task<OptimizePreviewDto> Ask(int? hd, int? uhd = null) => (await controller.Preview(null, null, null, hd, uhd, CancellationToken.None)).Value!.Preview!;

        Assert.Equal(1, (await Ask(null)).Candidates.Files);
        Assert.Equal(1, (await Ask(null, 200)).Candidates.Files);
        var left = await Ask(13);
        Assert.Equal(0, left.Candidates.Files);
        Assert.Equal("WithinLimit", Assert.Single(left.Skipped).Reason);

        _h.Config = new PluginConfiguration { OptimizeHdMbps = 13 };
        Assert.Equal(0, (await Ask(null)).Candidates.Files);
        Assert.Equal(1, (await Ask(0)).Candidates.Files);

        // The 4K rate is only 4K's: 26 Mbps here, for a film the 1080p rate would let through.
        _h.Scanner.Files.Clear();
        _h.Scanner.Files.Add(OptimizeTestData.File("Ronin (1998)", size: 26 * 900_000_000L, width: 3840, height: 2160, audioBitrate: null, path: _h.Library.Film(1000, "Ronin (1998)")));
        _h.Config = new PluginConfiguration { OptimizeHdMbps = 200, OptimizeUhdMbps = 30 };
        await _h.Storage.GetScanAsync(true, CancellationToken.None);
        Assert.Equal(0, (await Ask(0)).Candidates.Files);
        Assert.Equal(1, (await Ask(null, 25)).Candidates.Files);
        Assert.Equal(1, (await Ask(null, 0)).Candidates.Files);

        Assert.IsType<BadRequestObjectResult>((await controller.Preview(null, null, null, 201, null, CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Preview(null, null, null, null, -1, CancellationToken.None)).Result);
    }

    [Fact]
    public async Task ARun_TakesOnlyFilesOverTheDataRate()
    {
        var film = _h.Film();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeHdMbps = 14 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Empty(_h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));

        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeHdMbps = 12 };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        Assert.Single(_h.Tools.Encodes);
    }

    [Theory]
    [InlineData(OptimizeState.Undone, true, 1)]
    [InlineData(OptimizeState.Failed, true, 1)]
    [InlineData(OptimizeState.NoSaving, true, 1)]
    [InlineData(OptimizeState.Undone, false, 0)]
    public async Task AFileSaidToBeTriedAgain_Is_WhateverItsDataRate(OptimizeState state, bool retry, int encodes)
    {
        var film = _h.Film();
        _h.Film("Ronin (1998)");
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeHdMbps = 14 };
        _h.Journal.Save(new OptimizeRecord("j", film.ItemId, film.Name, film.Path!, film.Path!, null, "w", film.Size!.Value, 0, "h264", "hevc", "libx265", state, null, TestData.Now, Retry: retry));

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(encodes, _h.Tools.Encodes.Count);
    }

    [Fact]
    public async Task ADifferentFileWhereOneWasToBeTriedAgain_GoesByTheDataRate()
    {
        var film = _h.Film();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeHdMbps = 14 };
        _h.Journal.Save(new OptimizeRecord("j", film.ItemId, film.Name, film.Path!, film.Path!, null, "w", film.Size!.Value + 1, 0, "h264", "hevc", "libx265", OptimizeState.Failed, null, TestData.Now, Retry: true));

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Empty(_h.Tools.Encodes);
    }

    [Fact]
    public async Task AFileThatSavedNothingAtTheHighestQuality_IsTriedOnceMore_OnlyAtALowerOne()
    {
        _h.Film();
        _h.Tools.WorkSize = _ => 5000;
        async Task<int> EncodesAfterARunAt(string quality)
        {
            _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeQuality = quality };
            await _h.Service.RunAsync(_progress, CancellationToken.None);
            return _h.Tools.Encodes.Count;
        }

        Assert.Equal(1, await EncodesAfterARunAt(OptimizeSettings.Highest));
        Assert.Equal(1, await EncodesAfterARunAt(OptimizeSettings.Highest));
        Assert.Equal(2, await EncodesAfterARunAt(OptimizeSettings.Standard));
        Assert.Equal(2, await EncodesAfterARunAt(OptimizeSettings.Highest));
        Assert.Equal(2, await EncodesAfterARunAt(OptimizeSettings.Standard));
    }

    [Fact]
    public async Task TheChosenQuality_ReachesTheEncode_AndTheResult()
    {
        _h.Film();
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeQuality = OptimizeSettings.Highest };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Contains("-crf 20", Assert.Single(_h.Tools.EncodeArguments), StringComparison.Ordinal);
        Assert.Equal(OptimizeSettings.Highest, Assert.Single(_h.Journal.All()).Quality);
        Assert.Equal(OptimizeSettings.Highest, Assert.Single(_h.Service.Status().Recent).Quality);
    }

    [Fact]
    public async Task ThePreview_LeavesOutWhatTheOptimizerAlreadyDealtWith()
    {
        // Big enough for the rules, which read Jellyfin's database rather than these small files.
        var film = OptimizeTestData.File("Heat (1995)", path: _h.Library.Film(1000));
        _h.Scanner.Files.Add(film);
        var controller = Controller(Substitute.For<ITaskManager>());

        var before = (await controller.Preview(null, null, null, null, null, CancellationToken.None)).Value!;
        _h.Journal.Save(new OptimizeRecord("j", film.ItemId, film.Name, film.Path!, film.Path!, null, "w", film.Size!.Value, 0, "h264", "hevc", "libx265", OptimizeState.NoSaving, "bigger", TestData.Now));
        var after = (await controller.Preview(null, null, null, null, null, CancellationToken.None)).Value!;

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

    private async Task<(StorageFile Film, OptimizeRecord Record)> OptimizedThenSetToHighestAsync()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        _h.Config = new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen, OptimizeQuality = OptimizeSettings.Highest };
        return (film, _h.Journal.All().Single());
    }

    private Task<(bool Found, string? Problem)> RedoAsync(string id) => _h.Service.RedoAsync(id, CancellationToken.None);

    /// <summary>What Jellyfin's library says of a film's file from now on.</summary>
    private void Describe(StorageFile film, long size, string codec)
    {
        _h.Scanner.Files.RemoveAll(f => f.Path == film.Path);
        _h.Scanner.Files.Add(film with { Size = size, VideoCodec = codec });
    }

    private async Task Finish(Task run)
    {
        await Until(() =>
        {
            _h.Time.Advance(TimeSpan.FromSeconds(10));
            return run.IsCompleted;
        });
        await run;
    }

    private OptimizeController Controller(ITaskManager tasks) => new(_h.Storage, _h.ConfigStore, _h.Service, _h.Journal, tasks, _h.Compare);

    /// <summary>A film optimized, its file since replaced (as an upgrade leaves it), and the admin's agreement to
    /// delete its original given: held.</summary>
    private async Task<(Jellyfin.Plugin.Lumen.Storage.StorageFile Film, OptimizeRecord Record, OptimizeReplacedDto Asked)> HeldAsync()
    {
        var ronin = _h.Film("Ronin (1998)");
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        TempLibrary.Write(ronin.Path!, 700, (byte)'U');
        var asked = Assert.Single(_h.Service.DeleteOriginals(null)!.Replaced!);
        Assert.Equal(1, _h.Service.HoldReplaced([asked]).Held);
        Assert.True(File.Exists(record.Original));
        return (ronin, record, asked);
    }

    private async Task<(OptimizeRecord First, OptimizeRecord Second)> TwoHeldAsync()
    {
        var films = new[] { _h.Film("Ronin (1998)"), _h.Film("Thief (1981)") };
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        foreach (var film in films)
        {
            TempLibrary.Write(film.Path!, 700, (byte)'U');
        }

        var asked = _h.Service.DeleteOriginals(null)!.Replaced!;
        Assert.Equal(2, _h.Service.HoldReplaced(asked).Held);
        var held = _h.Journal.All().Where(r => r.Held).OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
        return (held[0], held[1]);
    }

    /// <summary>Puts a film the harness made in other libraries than Movies (or in none), in the scan.</summary>
    private StorageFile InLibraries(StorageFile file, params Guid[] libraries)
    {
        var moved = file with { LibraryIds = libraries };
        _h.Scanner.Files[_h.Scanner.Files.IndexOf(file)] = moved;
        return moved;
    }

    /// <summary>A button pressed from another thread while the files are locked: begun, and waiting for them, once
    /// this is made.</summary>
    private sealed class Press<T>
    {
        private readonly Thread _thread;
        private T _answer = default!;

        public Press(Func<T> press)
        {
            _thread = new Thread(() => _answer = press()) { IsBackground = true };
            _thread.Start();
            Assert.True(SpinWait.SpinUntil(() => _thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(30)));
        }

        public T Answer()
        {
            Assert.True(_thread.Join(TimeSpan.FromSeconds(30)));
            return _answer;
        }
    }

    private sealed class Progress : IProgress<double>
    {
        public double Last { get; private set; }

        public void Report(double value) => Last = value;
    }
}
