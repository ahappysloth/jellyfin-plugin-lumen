using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>
/// What happens to files when something went wrong part-way: a swap cut off by a crash or a failed move, a file that
/// isn't what the record says, a record that isn't what the disk says. On made-up files in a temp folder. The rule under
/// test throughout: a file is taken for the original or for the optimized file only at the size recorded for it, and
/// whatever can't be told for certain is left exactly as it is.
/// </summary>
public sealed class OptimizeRecoveryTests : IDisposable
{
    private readonly TempLibrary _library = new();

    public void Dispose()
    {
        OptimizeFiles.MoveForTests.Value = null;
        _library.Dispose();
    }

    // Placing.
    [Fact]
    public void ANewFileThatIsNoLongerTheSizeThatWasChecked_IsNotUsed()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 200);

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);

        Assert.False(result.Placed);
        Assert.Contains("changed after it was checked", result.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void WhenTheNewFileCannotGoIn_TheOriginalGoesStraightBack()
    {
        var source = _library.Film(1000, extension: ".avi");
        var plan = _library.Plan(source, 400);

        // A folder where the new file would go: the original moves aside, then the new file can't be moved in.
        Directory.CreateDirectory(plan.Final);

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);

        Assert.False(result.Placed);
        Assert.False(result.Stranded);
        Assert.Contains("put back", result.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
        Assert.False(File.Exists(plan.Original));
    }

    // Undo.
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(1400)]
    public void Undo_LeavesBothFiles_WhenTheKeptOriginalIsNotTheSizeItWas(int nowSize)
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Original!, nowSize, (byte)'D');

        var problem = OptimizeFiles.Undo(record).Problem;

        Assert.NotNull(problem);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal(400, new FileInfo(plan.Final).Length);
        Assert.Equal(nowSize, new FileInfo(plan.Original!).Length);
    }

    [Fact]
    public void Undo_OfACopy_KeepsIt_WhenTheLibrarysOwnFileIsGone()
    {
        var (record, plan) = Optimized(settings: _library.InFolder);
        File.Delete(plan.Source);

        var problem = OptimizeFiles.Undo(record).Problem;

        Assert.Contains("only one left", problem, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void Undo_OfACopy_KeepsIt_WhenTheLibrarysFileIsADifferentOne()
    {
        var (record, plan) = Optimized(settings: _library.InFolder);
        TempLibrary.Write(plan.Source, 300, (byte)'X');

        Assert.NotNull(OptimizeFiles.Undo(record).Problem);

        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'X', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void Undo_NeverWritesOverAFileAtItsAsidePath()
    {
        var (record, plan) = Optimized();
        var aside = Path.Combine(Path.GetDirectoryName(plan.Work)!, "undo-" + Path.GetFileName(plan.Work));
        TempLibrary.Write(aside, 50, (byte)'Z');

        var problem = OptimizeFiles.Undo(record).Problem;

        Assert.NotNull(problem);
        Assert.Equal((byte)'Z', TempLibrary.First(aside));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    // Recovery.
    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    public void Recover_APartCopiedNewFile_IsNotTakenForTheOriginal_WhichGoesBack(int partSize)
    {
        // Where a move is a copy (a library across disks), a crash can leave part of the new file in the library, the
        // whole of it still in the work folder, and the original aside.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Aside(plan);
        TempLibrary.Write(source, partSize, (byte)'N');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal((OptimizeState.Failed, true), (settled.State, settled.Retry));
        Assert.Contains("put back", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void Recover_AShorterFileItCannotShowIsItsOwn_IsNeverMarkedDone_OrDeleted()
    {
        // The swap finished (the work file is gone) but was never recorded, and what's in the library now is shorter
        // than the file that was verified: one a power cut truncated, or one another program has put there since.
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 100, (byte)'X');

        var settled = OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        // Neither Lumen's to delete nor fit to stand for the optimized file: the job stays open, with both files as
        // they are and the size that was verified still on record.
        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains(plan.Original!, settled.Reason, StringComparison.Ordinal);
        Assert.Equal(400, settled.OptimizedSize);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.NotNull(OptimizeFiles.DeleteOriginal(settled));

        // The admin takes the other file away: the original goes back at the next run.
        File.Delete(plan.Final);
        var back = OptimizeFiles.Recover(settled, TestData.Now);

        Assert.Equal(OptimizeState.Failed, back.State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(399)]
    public void Recover_AShorterFileThatIsNotTheStartOfTheNewOne_IsLeftAlone_ThoughTheWorkFileIsStillThere(int size)
    {
        // Stopped between the two moves: the original aside, the new file still in the work folder. Before the next
        // run another program puts a file of its own where the original was.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Aside(plan);
        TempLibrary.Write(plan.Final, size, (byte)'X');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("doesn't recognize", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Final));
        Assert.Equal(size, new FileInfo(plan.Final).Length);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.True(File.Exists(plan.Work));
    }

    [Fact]
    public void Recover_IntoAnotherFolder_LeavesAShorterFileThatIsNotTheStartOfTheNewOne()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        TempLibrary.Write(plan.Final, 100, (byte)'X');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Theory]
    [InlineData(0, 400, true)]
    [InlineData(1, 400, true)]
    [InlineData(399, 400, true)]
    [InlineData(400, 400, false)]
    [InlineData(500, 400, false)]
    public void IsPartOf_IsTrueOnlyForAShorterFileWithTheSameBytes(int part, int whole, bool expected)
    {
        var a = Path.Combine(_library.Base, "part.bin");
        var b = Path.Combine(_library.Base, "whole.bin");
        TempLibrary.Write(a, part, (byte)'N');
        TempLibrary.Write(b, whole, (byte)'N');

        Assert.Equal(expected, OptimizeFiles.IsPartOf(a, b));
    }

    [Theory]
    [InlineData(399, true)]
    [InlineData(400, true)]
    [InlineData(500, false)]
    public void IsPartOf_CanCountACopyThatGotToTheEnd(int part, bool expected)
    {
        var a = Path.Combine(_library.Base, "part.bin");
        var b = Path.Combine(_library.Base, "whole.bin");
        TempLibrary.Write(a, part, (byte)'N');
        TempLibrary.Write(b, 400, (byte)'N');

        Assert.Equal(expected, OptimizeFiles.IsPartOf(a, b, orAll: true));

        // The same length with other bytes is another file, not a copy.
        TempLibrary.Write(a, 400, (byte)'X');
        Assert.False(OptimizeFiles.IsPartOf(a, b, orAll: true));
    }

    [Fact]
    public void IsPartOf_LooksAtTheBytes_AtBothEnds_AndIsFalseForWhatItCannotRead()
    {
        var whole = Path.Combine(_library.Base, "whole.bin");
        var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(whole, bytes);
        var part = Path.Combine(_library.Base, "part.bin");

        File.WriteAllBytes(part, bytes[..200_000]);
        Assert.True(OptimizeFiles.IsPartOf(part, whole));

        // The same length and the same start, with another ending: a different file.
        var other = bytes[..200_000];
        other[^1] ^= 0xFF;
        File.WriteAllBytes(part, other);
        Assert.False(OptimizeFiles.IsPartOf(part, whole));

        other = bytes[..200_000];
        other[0] ^= 0xFF;
        File.WriteAllBytes(part, other);
        Assert.False(OptimizeFiles.IsPartOf(part, whole));

        Assert.False(OptimizeFiles.IsPartOf(Path.Combine(_library.Base, "missing.bin"), whole));
        Assert.False(OptimizeFiles.IsPartOf(part, Path.Combine(_library.Base, "missing.bin")));
    }

    [Fact]
    public void Recover_AFileItDoesNotRecognize_IsLeftAlone_AndTheJobStaysOpen()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, null);
        Aside(plan);
        TempLibrary.Write(source, 700, (byte)'X');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains(plan.Original!, settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(source));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void Recover_AnEarlierOriginalAside_IsNotTakenForThisOne()
    {
        // The swap was refused because an older original was already kept at that path, and the record of that was
        // never saved: the library's file is one that was never optimized.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, null);
        TempLibrary.Write(plan.Original!, 5000, (byte)'E');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Contains("in place", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal((byte)'E', TempLibrary.First(plan.Original!));
        Assert.NotNull(OptimizeFiles.Undo(settled).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void Recover_WithItsDriveOffline_StaysOpen_AndFinishesOnceItIsBack()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, null);
        var held = Path.Combine(_library.Base, "offline.mkv");
        File.Move(source, held);
        var record = OptimizeFilesTests.Record(plan, OptimizeState.Swapping);

        var offline = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, offline.State);
        Assert.NotNull(offline.Reason);

        // The drive comes back, with the original where the swap had moved it.
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(held, plan.Original!);
        var back = OptimizeFiles.Recover(offline, TestData.Now);

        Assert.Equal(OptimizeState.Failed, back.State);
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void Recover_WithANewContainer_ClearsThePartCopy_AndRestoresTheOriginalsName()
    {
        var source = _library.Film(1000, extension: ".avi");
        var plan = _library.Plan(source, 400);
        Aside(plan);
        TempLibrary.Write(plan.Final, 150, (byte)'N');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Final));
    }

    [Fact]
    public void Recover_IntoAnotherFolder_ClearsItsOwnPartCopy()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        TempLibrary.Write(plan.Final, 150, (byte)'N');

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal((OptimizeState.Failed, true), (settled.State, settled.Retry));
        Assert.False(File.Exists(plan.Final));
        Assert.False(File.Exists(plan.Work));
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void Recover_AfterAMoveThatFailedBothWays_PutsTheOriginalBack()
    {
        // As a swap leaves things when the new file couldn't be moved in and the original couldn't be moved back: the
        // original aside, the work file kept, nothing in the library, and the job still open.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Aside(plan);
        var open = OptimizeFilesTests.Record(plan, OptimizeState.Swapping) with { Reason = "The original is safe." };

        var settled = OptimizeFiles.Recover(open, TestData.Now);

        Assert.Equal((OptimizeState.Failed, true), (settled.State, settled.Retry));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Work));
    }

    // A record the disk has moved on from.
    [Fact]
    public void Reconcile_SeesAnUndoThatWasNeverRecorded()
    {
        var (record, _) = Optimized();
        Assert.Null(OptimizeFiles.Undo(record).Problem);

        var now = OptimizeFiles.Reconcile(record, TestData.Now);

        Assert.Equal(OptimizeState.Undone, now.State);
        Assert.False(now.OriginalKept);
    }

    [Fact]
    public void Reconcile_SeesADeletedOriginalThatWasNeverRecorded()
    {
        var (record, _) = Optimized();
        Assert.Null(OptimizeFiles.DeleteOriginal(record));

        var now = OptimizeFiles.Reconcile(record, TestData.Now);

        Assert.Equal(OptimizeState.Done, now.State);
        Assert.Equal(TestData.Now, now.OriginalDeletedAt);
    }

    [Fact]
    public void Reconcile_ChangesNothing_WhenTheRecordIsRight_OrTheDiskSaysNothing()
    {
        var (right, _) = Optimized();
        var (offline, plan) = Optimized("Ronin (1998)");
        File.Delete(plan.Original!);
        File.Delete(plan.Final);

        Assert.Same(right, OptimizeFiles.Reconcile(right, TestData.Now));
        Assert.Same(offline, OptimizeFiles.Reconcile(offline, TestData.Now));
    }

    [Fact]
    public void Reconcile_SaysNothing_WhileLumensFolderIsOutOfReach()
    {
        var (record, plan) = Optimized();
        var away = Path.Combine(_library.Base, "offline");
        Directory.Move(plan.Hidden, away);

        Assert.Same(record, OptimizeFiles.Reconcile(record, TestData.Now));

        Directory.Move(away, plan.Hidden);
        Assert.Same(record, OptimizeFiles.Reconcile(record, TestData.Now));
        Assert.Null(OptimizeFiles.Undo(record).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void Reconcile_TakesBackAnOriginalThatWasOnlyOutOfReach()
    {
        // One disk of a pool offline: Lumen's folder is there, the kept original isn't, the optimized file is.
        var (record, plan) = Optimized();
        var away = Path.Combine(_library.Base, "offline.mkv");
        File.Move(plan.Original!, away);

        var gone = OptimizeFiles.Reconcile(record, TestData.Now);

        Assert.NotNull(gone.OriginalDeletedAt);
        Assert.NotNull(OptimizeFiles.Undo(gone).Problem);

        // The disk comes back.
        File.Move(away, plan.Original!);
        var back = OptimizeFiles.Reconcile(gone, TestData.Now);

        Assert.True(back.OriginalKept);
        Assert.Null(OptimizeFiles.Undo(back).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
    }

    [Fact]
    public void Reconcile_DoesNotTakeBackAFileThatIsNotTheSizeTheOriginalWas()
    {
        var (record, plan) = Optimized();
        Assert.Null(OptimizeFiles.DeleteOriginal(record));
        var deleted = record with { OriginalDeletedAt = TestData.Now };
        TempLibrary.Write(plan.Original!, 700, (byte)'X');

        Assert.Same(deleted, OptimizeFiles.Reconcile(deleted, TestData.Now));
    }

    [Fact]
    public void Reconcile_TakesBackAnOriginal_EvenWhenTheOptimizedFileHasGoneMeanwhile()
    {
        // When the original is the only copy left is when putting it back matters most.
        var (record, plan) = Optimized();
        var away = Path.Combine(_library.Base, "offline.mkv");
        File.Move(plan.Original!, away);
        var gone = OptimizeFiles.Reconcile(record, TestData.Now);
        Assert.NotNull(gone.OriginalDeletedAt);
        File.Delete(plan.Final);
        File.Move(away, plan.Original!);

        var back = OptimizeFiles.Reconcile(gone, TestData.Now);

        Assert.True(back.OriginalKept);
        Assert.Null(OptimizeFiles.Undo(back).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
    }

    // Deleting an original.
    [Theory]
    [InlineData(700)]
    [InlineData(1400)]
    public void DeleteOriginal_LeavesAKeptFileThatIsNotTheSizeTheOriginalWas(int nowSize)
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Original!, nowSize, (byte)'X');

        var problem = OptimizeFiles.DeleteOriginal(record);

        Assert.Contains("isn't the original", problem, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    // Moves that fail the way a dropped share makes them fail.
    [Fact]
    public void WhenMovingTheOriginalAsideErrorsAfterItHappened_TheJobStaysOpen_AndRecoveryPutsItBack()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        var read = FileStamp.Of(source)!.Value;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            File.Move(from, to);
            throw new IOException("The network path was not found.");
        };

        var result = OptimizeFiles.Place(plan, read, 400);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.False(result.Placed);
        Assert.True(result.Stranded);
        Assert.Contains(plan.Original!, result.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal((OptimizeState.Failed, true), (settled.State, settled.Retry));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void WhenMovingTheOriginalAsideFailsOutright_NothingHasMoved_AndTheJobIsClosed()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        OptimizeFiles.MoveForTests.Value = (_, _) => throw new IOException("Access denied.");

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.False(result.Placed || result.Stranded);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(plan.Work));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileThatTurnsUpWhereAMoveWasGoing_IsNeverClearedAsALeftover(bool replacing)
    {
        // Not there when Place looked, there by the time it moved: an earlier original whose disk came back, or what
        // another program wrote into the other folder.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, replacing ? null : _library.InFolder);
        var target = replacing ? plan.Original! : plan.Final;
        OptimizeFiles.MoveForTests.Value = (_, to) =>
        {
            TempLibrary.Write(to, 300, (byte)'X');
            throw new IOException("The file exists.");
        };

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.False(result.Placed || result.Stranded);
        Assert.Equal((byte)'X', TempLibrary.First(target));
        Assert.Equal(300, new FileInfo(target).Length);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePartOfACopyAMoveLeftBehind_IsCleared(bool replacing)
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, replacing ? null : _library.InFolder);
        var target = replacing ? plan.Original! : plan.Final;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            // A move across disks is a copy: this much of it was written when the disk filled.
            TempLibrary.Write(to, 300, TempLibrary.First(from));
            throw new IOException("No space left on device.");
        };

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.False(result.Placed || result.Stranded);
        Assert.False(File.Exists(target));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
    }

    [Fact]
    public void AWholeCopyOfTheOriginal_LeftByAMoveThatCouldNotTakeTheOriginalAway_IsCleared()
    {
        // A folder Jellyfin can read but not change: the move copies the original aside, then can't remove it.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            File.Copy(from, to);
            throw new UnauthorizedAccessException("Access to the path is denied.");
        };

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.False(result.Placed || result.Stranded);
        Assert.False(File.Exists(plan.Original));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
    }

    [Fact]
    public void WhenTheNewFileCannotGoIn_AndTheOriginalCannotGoBack_TheJobStaysOpen_AndRecoveryPutsItBack()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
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

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.True(result.Stranded);
        Assert.False(File.Exists(source));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    // Links.
    [Fact]
    public void Sweep_NeverClearsAFolderItsWorkFolderIsOnlyALinkTo()
    {
        var hidden = Path.Combine(_library.Root, ".lumen");
        var elsewhere = Path.Combine(_library.Base, "elsewhere");
        var theirs = Path.Combine(elsewhere, "0123456789abcdef0123456789abcdef.mkv");
        TempLibrary.Write(theirs, 50);
        Directory.CreateDirectory(hidden);
        Directory.CreateSymbolicLink(Path.Combine(hidden, "work"), elsewhere);

        Assert.Equal(0, OptimizeFiles.Sweep(hidden, new HashSet<string>()));
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public void Sweep_NeverClearsThroughALinkedLumenFolder()
    {
        var elsewhere = Path.Combine(_library.Base, "elsewhere");
        var theirs = Path.Combine(elsewhere, "work", "0123456789abcdef0123456789abcdef.mkv");
        TempLibrary.Write(theirs, 50);
        var hidden = Path.Combine(_library.Root, ".lumen");
        Directory.CreateSymbolicLink(hidden, elsewhere);

        Assert.Equal(0, OptimizeFiles.Sweep(hidden, new HashSet<string>()));
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public void Place_MovesNothingThroughALinkedOriginalsFolder()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        var elsewhere = Path.Combine(_library.Base, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Path.Combine(plan.Hidden, "originals"), elsewhere);

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);

        Assert.False(result.Placed);
        Assert.Contains("link", result.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public void AFolderMadeALinkAfterAFileWasOptimized_IsNotMovedOrDeletedThrough()
    {
        // The originals folder is swapped for a link to a folder holding a file of the same name and size.
        var (record, plan) = Optimized();
        var originals = Path.Combine(plan.Hidden, "originals");
        var elsewhere = Path.Combine(_library.Base, "elsewhere");
        Directory.Move(originals, elsewhere);
        Directory.CreateSymbolicLink(originals, elsewhere);
        var theirs = Path.Combine(elsewhere, Path.GetRelativePath(originals, plan.Original!));

        Assert.Contains("link", OptimizeFiles.Undo(record).Problem, StringComparison.Ordinal);
        Assert.Contains("link", OptimizeFiles.DeleteOriginal(record), StringComparison.Ordinal);

        Assert.Equal((byte)'O', TempLibrary.First(theirs));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void Reconcile_ThroughAFolderThatHasBecomeALink_SaysNothingAboutTheOriginal()
    {
        // The originals folder now points at an empty one: the original isn't seen, though it was never deleted.
        var (record, plan) = Optimized();
        var originals = Path.Combine(plan.Hidden, "originals");
        Directory.Move(originals, Path.Combine(_library.Base, "moved"));
        Directory.CreateSymbolicLink(originals, Directory.CreateDirectory(Path.Combine(_library.Base, "empty")).FullName);

        var seen = OptimizeFiles.Reconcile(record, TestData.Now);

        Assert.Equal(OptimizeState.Done, seen.State);
        Assert.Null(seen.OriginalDeletedAt);
    }

    [Fact]
    public void Recover_ThroughAFolderThatHasBecomeALink_LeavesTheJobOpen_AndTouchesNothing()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Aside(plan);
        var originals = Path.Combine(plan.Hidden, "originals");
        var elsewhere = Path.Combine(_library.Base, "elsewhere");
        Directory.Move(originals, elsewhere);
        Directory.CreateSymbolicLink(originals, elsewhere);

        var settled = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("link", settled.Reason, StringComparison.Ordinal);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(plan.Work));
        Assert.Single(Directory.EnumerateFiles(elsewhere, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Link_FindsNone_InOrdinaryFolders_IncludingOnesNotMadeYet()
    {
        var plan = _library.Plan(_library.Film(1000), 400);

        Assert.Null(OptimizeFiles.Link(plan.Hidden, plan.Work));
        Assert.Null(OptimizeFiles.Link(plan.Hidden, plan.Original!));
    }

    [Theory]
    [InlineData("holiday.mkv")]
    [InlineData("undo-holiday.mkv")]
    [InlineData("0123456789abcdef0123456789abcde.mkv")]
    [InlineData("0123456789abcdef0123456789abcdef0.mkv")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF.mkv")]
    [InlineData("0123456789abcdef0123456789abcdeg.mkv")]
    [InlineData("undo-undo-0123456789abcdef0123456789abcdef.mkv")]
    [InlineData("copy of 0123456789abcdef0123456789abcdef.mkv")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef.db")]
    [InlineData("0123456789abcdef0123456789abcdef.mkv.part")]
    public void Sweep_LeavesAFileThatIsNotNamedLikeLumensOwn(string name)
    {
        var hidden = Path.Combine(_library.Root, ".lumen");
        var theirs = Path.Combine(hidden, "work", name);
        TempLibrary.Write(theirs, 300);

        Assert.Equal(0, OptimizeFiles.Sweep(hidden, new HashSet<string>()));
        Assert.True(File.Exists(theirs));
    }

    // Leftovers.
    [Fact]
    public void Sweep_ClearsLeftoverWorkFiles_ButNotThoseOfJobsStillOpen()
    {
        var hidden = Path.Combine(_library.Root, ".lumen");
        var open = Path.Combine(hidden, "work", "0123456789abcdef0123456789abcdef.mkv");
        TempLibrary.Write(open, 400);
        TempLibrary.Write(Path.Combine(hidden, "work", "fedcba9876543210fedcba9876543210.mkv"), 300);
        TempLibrary.Write(Path.Combine(hidden, "work", "undo-00112233445566778899aabbccddeeff.mp4"), 300);
        TempLibrary.Write(Path.Combine(hidden, "work", "aabbccddeeff00112233445566778899.MKV"), 300);
        TempLibrary.Write(Path.Combine(hidden, "originals", "Heat (1995)", "Heat (1995).mkv"), 1000);

        var gone = OptimizeFiles.Sweep(hidden, new HashSet<string> { open });

        Assert.Equal(3, gone);
        Assert.Equal([open], Directory.EnumerateFiles(Path.Combine(hidden, "work")));
        Assert.True(File.Exists(Path.Combine(hidden, "originals", "Heat (1995)", "Heat (1995).mkv")));
        Assert.Equal(0, OptimizeFiles.Sweep(Path.Combine(_library.Base, "nowhere"), new HashSet<string>()));
    }

    [Fact]
    public void Flush_SaysWhetherTheFileIsOnTheDisk()
    {
        var source = _library.Film(1000);

        Assert.True(OptimizeFiles.Flush(source));
        Assert.False(OptimizeFiles.Flush(Path.Combine(_library.Root, "missing.mkv")));
        Assert.Equal(1000, new FileInfo(source).Length);
    }

    /// <summary>The first move of a swap: the original goes to where it's kept.</summary>
    private static void Aside(OptimizePlan plan)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(plan.Source, plan.Original!);
    }

    /// <summary>A film optimized from 1000 to 400 bytes, as a finished job leaves it.</summary>
    private (OptimizeRecord Record, OptimizePlan Plan) Optimized(string name = "Heat (1995)", OptimizeSettings? settings = null)
    {
        var source = _library.Film(1000, name);
        var plan = _library.Plan(source, 400, settings);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        return (OptimizeFilesTests.Record(plan, OptimizeState.Done), plan);
    }
}
