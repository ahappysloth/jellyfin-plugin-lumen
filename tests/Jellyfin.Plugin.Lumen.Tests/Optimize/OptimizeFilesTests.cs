using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>
/// The file moves, on made-up files in a temp folder. The rule under test throughout: a new file takes an original's
/// place only when it's known to be smaller, and an original is never out of reach.
/// </summary>
public sealed class OptimizeFilesTests : IDisposable
{
    private readonly TempLibrary _library = new();

    public void Dispose() => _library.Dispose();

    // Placing: the size rule.
    [Fact]
    public void ASmallerFile_TakesTheOriginalsPlace_AndTheOriginalIsKept()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);

        var result = Place(plan, FileStamp.Of(source)!.Value);

        Assert.Equal(new PlaceResult(true, SizeVerdict.Smaller, 1000, 400, null), result);
        Assert.Equal((byte)'N', TempLibrary.First(source));
        Assert.Equal(400, new FileInfo(source).Length);
        Assert.Equal(Path.Combine(_library.Root, ".lumen", "originals", "Heat (1995)", "Heat (1995).mkv"), plan.Original);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal(1000, new FileInfo(plan.Original!).Length);
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void ALargerFile_IsDiscarded_AndTheOriginalIsUntouched()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 1400);

        var result = Place(plan, FileStamp.Of(source)!.Value);

        Assert.Equal(new PlaceResult(false, SizeVerdict.Larger, 1000, 1400, null), result);
        AssertUntouched(source, plan);
    }

    [Fact]
    public void AnEqualFile_IsDiscarded_AndTheOriginalIsUntouched()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 1000);

        var result = Place(plan, FileStamp.Of(source)!.Value);

        Assert.Equal(new PlaceResult(false, SizeVerdict.Equal, 1000, 1000, null), result);
        AssertUntouched(source, plan);
    }

    [Fact]
    public void AFileOneByteSmaller_IsEnough_AndOneByteLargerIsNot()
    {
        var smaller = _library.Film(1000, "A");
        var larger = _library.Film(1000, "B");

        Assert.True(Place(_library.Plan(smaller, 999, id: "a"), FileStamp.Of(smaller)!.Value).Placed);
        Assert.False(Place(_library.Plan(larger, 1001, id: "b"), FileStamp.Of(larger)!.Value).Placed);
        Assert.Equal((byte)'O', TempLibrary.First(larger));
    }

    [Fact]
    public void AMissingNewFile_IsAnUnknownSize_AndTheOriginalIsUntouched()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, null);

        var result = Place(plan, FileStamp.Of(source)!.Value);

        Assert.Equal(new PlaceResult(false, SizeVerdict.Unknown, 1000, null, null), result);
        AssertUntouched(source, plan);
    }

    [Fact]
    public void AnEmptyNewFile_IsAnUnknownSize_NotASmallerOne()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 0);

        var result = Place(plan, FileStamp.Of(source)!.Value);

        Assert.Equal(SizeVerdict.Unknown, result.Verdict);
        Assert.False(result.Placed);
        AssertUntouched(source, plan);
    }

    [Fact]
    public void AnOriginalThatCannotBeMeasured_IsAnUnknownSize_AndNothingMoves()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        var read = FileStamp.Of(source)!.Value;
        File.Delete(source);

        var result = Place(plan, read);

        Assert.Equal(new PlaceResult(false, SizeVerdict.Unknown, null, 400, null), result);
        Assert.False(File.Exists(source));
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(plan.Work));
    }

    // Placing: the other reasons to leave an original alone.
    [Fact]
    public void AnOriginalThatChangedDuringTheEncode_IsLeftAlone()
    {
        var source = _library.Film(1000);
        var read = FileStamp.Of(source)!.Value;
        var plan = _library.Plan(source, 400);
        TempLibrary.Write(source, 2000, (byte)'X');

        var result = Place(plan, read);

        Assert.False(result.Placed);
        Assert.Contains("changed", result.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Work));
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void AnEarlierKeptOriginal_IsNeverOverwritten()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        TempLibrary.Write(plan.Original!, 5000, (byte)'E');

        var result = Place(plan, FileStamp.Of(source)!.Value);

        Assert.False(result.Placed);
        Assert.NotNull(result.Problem);
        Assert.Equal((byte)'E', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void ANewContainer_GoesBesideTheOriginalsName_UnlessAFileIsAlreadyThere()
    {
        var source = _library.Film(1000, extension: ".avi");
        var plan = _library.Plan(source, 400);

        Assert.Equal(Path.ChangeExtension(source, ".mkv"), plan.Final);
        TempLibrary.Write(plan.Final, 700, (byte)'S');
        var blocked = Place(plan, FileStamp.Of(source)!.Value);

        Assert.False(blocked.Placed);
        Assert.Equal((byte)'S', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(source));

        File.Delete(plan.Final);
        var placed = Place(_library.Plan(source, 400), FileStamp.Of(source)!.Value);

        Assert.True(placed.Placed);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.False(File.Exists(source));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void IntoAnotherFolder_TheLibraryIsNeverTouched_AndTheSizeRuleStillHolds()
    {
        var source = _library.Film(1000);
        var smaller = _library.Plan(source, 400, _library.InFolder);

        var placed = Place(smaller, FileStamp.Of(source)!.Value);

        Assert.True(placed.Placed);
        Assert.Null(smaller.Original);
        Assert.Equal(Path.Combine(_library.Base, "Optimized", "Movies", "Heat (1995)", "Heat (1995).mkv"), smaller.Final);
        Assert.Equal((byte)'N', TempLibrary.First(smaller.Final));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);

        File.Delete(smaller.Final);
        var larger = _library.Plan(source, 1400, _library.InFolder);
        var kept = Place(larger, FileStamp.Of(source)!.Value);

        Assert.Equal(SizeVerdict.Larger, kept.Verdict);
        Assert.False(File.Exists(larger.Final));
        Assert.False(File.Exists(larger.Work));
    }

    [Fact]
    public void LumensFolder_IsMarkedForJellyfinToIgnore()
    {
        var hidden = Path.Combine(_library.Root, ".lumen");

        OptimizeFiles.Hide(hidden);
        OptimizeFiles.Hide(hidden);

        Assert.True(File.Exists(Path.Combine(hidden, ".ignore")));
        Assert.Equal(0, new FileInfo(Path.Combine(hidden, ".ignore")).Length);
    }

    // Undo.
    [Fact]
    public void Undo_PutsTheOriginalBack_AndTakesTheOptimizedFileAway()
    {
        var (record, plan) = Optimized();

        var problem = OptimizeFiles.Undo(record).Problem;

        Assert.Null(problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(plan.Original));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(plan.Hidden, "work")));

        // The emptied folders under originals go too; Lumen's own folder stays.
        Assert.False(Directory.Exists(Path.Combine(plan.Hidden, "originals", "Heat (1995)")));
        Assert.True(Directory.Exists(plan.Hidden));
    }

    [Fact]
    public void Undo_WithANewContainer_RestoresTheOriginalsOwnName()
    {
        var (record, plan) = Optimized(extension: ".avi");

        Assert.Null(OptimizeFiles.Undo(record).Problem);

        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(plan.Final));
    }

    [Fact]
    public void Undo_LeavesAFileThatIsNoLongerTheOneLumenWrote()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 600, (byte)'U');

        var problem = OptimizeFiles.Undo(record).Problem;

        Assert.NotNull(problem);
        Assert.Equal((byte)'U', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void Undo_WhenTheOptimizedFileIsGone_StillPutsTheOriginalBack()
    {
        var (record, plan) = Optimized();
        File.Delete(plan.Final);
        TempLibrary.Artwork(plan.Final);

        Assert.Null(OptimizeFiles.Undo(record).Problem);

        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void Undo_WithoutAKeptOriginal_ChangesNothing()
    {
        var (record, plan) = Optimized();
        File.Delete(plan.Original!);

        var problem = OptimizeFiles.Undo(record).Problem;

        Assert.NotNull(problem);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Theory]
    [InlineData(OptimizeState.NoSaving)]
    [InlineData(OptimizeState.Failed)]
    [InlineData(OptimizeState.Undone)]
    [InlineData(OptimizeState.Swapping)]
    public void Undo_IsOnlyForAFinishedOptimization(OptimizeState state)
    {
        var (record, plan) = Optimized();

        Assert.NotNull(OptimizeFiles.Undo(record with { State = state }).Problem);

        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void Undo_OfAFileOptimizedIntoAnotherFolder_RemovesOnlyThatCopy()
    {
        var (record, plan) = Optimized(settings: _library.InFolder);

        Assert.Null(OptimizeFiles.Undo(record).Problem);

        Assert.False(File.Exists(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    // Deleting an original.
    [Fact]
    public void AnOriginal_IsDeletedWhileItsSmallerOptimizedFileIsInPlace()
    {
        var (record, plan) = Optimized();

        Assert.Null(OptimizeFiles.DeleteOriginal(record));

        Assert.False(File.Exists(plan.Original));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void AnOriginal_IsKeptWhenTheOptimizedFileIsMissing()
    {
        var (record, plan) = Optimized();
        File.Delete(plan.Final);

        Assert.NotNull(OptimizeFiles.DeleteOriginal(record));

        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingIsDeleted_WhenAnotherFileTakesTheOptimizedOnesPlaceOrTheOriginals_AfterItWasRead(bool optimized)
    {
        var (record, plan) = Optimized();
        record = record with { OptimizedPrint = OptimizeFiles.Print(plan.Final) };

        // Smaller still, as a copy that has only begun; or bigger than the optimized file, as an original is.
        var (taken, size) = optimized ? (plan.Final, 1) : (plan.Original!, 800);
        OptimizeFiles.PrintedForTests.Value = path =>
        {
            if (path == plan.Final)
            {
                File.WriteAllBytes(taken, new byte[size]);
            }
        };
        try
        {
            Assert.Contains("changed", OptimizeFiles.DeleteOriginal(record), StringComparison.Ordinal);
        }
        finally
        {
            OptimizeFiles.PrintedForTests.Value = null;
        }

        Assert.Equal(size, new FileInfo(taken).Length);
        Assert.True(File.Exists(plan.Original));
    }

    [Fact]
    public void AnOriginal_IsKeptWhenTheOptimizedFileGoes_WhileTheOriginalIsBeingRead()
    {
        // An upgrade or a delete in the library just then: the original is the only copy left.
        var (record, plan) = Optimized();
        record = record with { SourcePrint = OptimizeFiles.Print(plan.Original!), OptimizedPrint = OptimizeFiles.Print(plan.Final) };
        OptimizeFiles.PrintedForTests.Value = path =>
        {
            if (path == plan.Original)
            {
                File.Delete(plan.Final);
            }
        };
        try
        {
            Assert.Contains("only copy", OptimizeFiles.DeleteOriginal(record), StringComparison.Ordinal);
        }
        finally
        {
            OptimizeFiles.PrintedForTests.Value = null;
        }

        Assert.False(File.Exists(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Theory]
    [InlineData(399)]
    [InlineData(1000)]
    [InlineData(1400)]
    [InlineData(0)]
    public void AnOriginal_IsKeptWhenTheOptimizedFileIsNoLongerTheOneLumenWrote(int nowSize)
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, nowSize, (byte)'U');

        Assert.NotNull(OptimizeFiles.DeleteOriginal(record));

        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void AnOriginal_IsKeptWhenTheRecordedSizesSayTheOptimizedFileIsNoSmaller()
    {
        // A record can't normally say this; if one ever does, the disk decides, and the original stays.
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 1000, (byte)'N');

        Assert.NotNull(OptimizeFiles.DeleteOriginal(record with { OptimizedSize = 1000 }));

        Assert.True(File.Exists(plan.Original));
    }

    [Fact]
    public void AnOriginalAlreadyDeleted_OrNeverMovedAside_IsNotDeletedAgain()
    {
        var (record, _) = Optimized();
        var (inFolder, plan) = Optimized("Ronin (1998)", _library.InFolder);

        Assert.NotNull(OptimizeFiles.DeleteOriginal(record with { OriginalDeletedAt = TestData.Now }));
        Assert.NotNull(OptimizeFiles.DeleteOriginal(inFolder));

        Assert.True(File.Exists(record.Original));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    // Recovery after an interrupted swap.
    [Fact]
    public void Recover_BeforeAnythingMoved_FailsTheJob_WithTheOriginalInPlace()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);

        var settled = OptimizeFiles.Recover(Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void Recover_BetweenTheTwoMoves_PutsTheOriginalBack()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(source, plan.Original!);

        var settled = OptimizeFiles.Recover(Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void Recover_AfterBothMoves_FinishesTheJob()
    {
        var (record, plan) = Optimized();

        var settled = OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal(OptimizeState.Done, settled.State);
        Assert.Equal(400, settled.OptimizedSize);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void Recover_IntoAnotherFolder_IsDoneOnlyWhenTheFileGotThere()
    {
        var source = _library.Film(1000);
        var notMoved = _library.Plan(source, 400, _library.InFolder);
        var (moved, _) = Optimized("Ronin (1998)", _library.InFolder);

        var failed = OptimizeFiles.Recover(Record(notMoved, OptimizeState.Swapping), TestData.Now);
        var done = OptimizeFiles.Recover(moved with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal(OptimizeState.Failed, failed.State);
        Assert.False(File.Exists(notMoved.Work));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(OptimizeState.Done, done.State);
    }

    [Fact]
    public void Recover_IntoAnotherFolder_DoesNotTakeSomeoneElsesFileForItsOwn()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, null, _library.InFolder);
        TempLibrary.Write(plan.Final, 700, (byte)'S');

        var settled = OptimizeFiles.Recover(Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.NotNull(OptimizeFiles.Undo(settled).Problem);
        Assert.Equal((byte)'S', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void Recover_LeavesASettledRecordAlone()
    {
        var (record, _) = Optimized();

        Assert.Same(record, OptimizeFiles.Recover(record, TestData.Now));
    }

    internal static OptimizeRecord Record(OptimizePlan plan, OptimizeState state, long sourceSize = 1000, long optimizedSize = 400) => new(
        "job1",
        Guid.NewGuid(),
        "Heat (1995)",
        plan.Source,
        plan.Final,
        plan.Original,
        plan.Work,
        sourceSize,
        optimizedSize,
        "h264",
        "hevc",
        "libx265",
        state,
        null,
        TestData.Now);

    /// <summary>Places a work file taken as verified at the size it has.</summary>
    private static PlaceResult Place(OptimizePlan plan, FileStamp read) => OptimizeFiles.Place(plan, read, OptimizeFiles.ActualSize(plan.Work) ?? 0);

    private static void AssertUntouched(string source, OptimizePlan plan)
    {
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(plan.Work));
    }

    /// <summary>A film optimized from 1000 to 400 bytes, as a finished job leaves it.</summary>
    private (OptimizeRecord Record, OptimizePlan Plan) Optimized(string name = "Heat (1995)", OptimizeSettings? settings = null, string extension = ".mkv")
    {
        var source = _library.Film(1000, name, extension);
        var plan = _library.Plan(source, 400, settings);
        Assert.True(Place(plan, FileStamp.Of(source)!.Value).Placed);
        return (Record(plan, OptimizeState.Done), plan);
    }
}
