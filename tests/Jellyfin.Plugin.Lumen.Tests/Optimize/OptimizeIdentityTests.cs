using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>
/// How Lumen knows its files again, and what that protects: a file is the original or the optimized one only with the
/// fingerprint recorded for it, a leftover only when it's byte for byte the start of the file being moved, a move
/// between disks only gives up the first file once the copy is safe, and an Undo is on record before a file moves. On
/// made-up files in a temp folder.
/// </summary>
public sealed class OptimizeIdentityTests : IDisposable
{
    private readonly OptimizeHarness _h = new();
    private readonly IProgress<double> _progress = new Progress<double>();

    private TempLibrary Library => _h.Library;

    public void Dispose()
    {
        OptimizeFiles.MoveForTests.Value = null;
        OptimizeFiles.RenameForTests.Value = null;
        _h.Dispose();
    }

    // Fingerprints.
    [Fact]
    public void Print_IsTheSameForTheSameBytes_AndTellsApartTwoFilesOfOneSize()
    {
        var a = Path.Combine(Library.Base, "a.bin");
        var b = Path.Combine(Library.Base, "b.bin");
        TempLibrary.Write(a, 1000, (byte)'O');
        TempLibrary.Write(b, 1000, (byte)'O');
        Assert.Equal(OptimizeFiles.Print(a), OptimizeFiles.Print(b));

        TempLibrary.Write(b, 1000, (byte)'X');
        Assert.NotEqual(OptimizeFiles.Print(a), OptimizeFiles.Print(b));

        TempLibrary.Write(b, 999, (byte)'O');
        Assert.NotEqual(OptimizeFiles.Print(a), OptimizeFiles.Print(b));
        Assert.Null(OptimizeFiles.Print(Path.Combine(Library.Base, "missing.bin")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1_500_000)]
    [InlineData(2_999_999)]
    public void Print_OfAFileTooBigToReadWhole_LooksAtItsStartItsEndAndBetween(int changedAt)
    {
        var bytes = Enumerable.Range(0, 3_000_000).Select(i => (byte)(i % 251)).ToArray();
        var a = Path.Combine(Library.Base, "a.bin");
        var b = Path.Combine(Library.Base, "b.bin");
        File.WriteAllBytes(a, bytes);

        // A stretch as long as the gap between two looks, so one of them lands in it wherever they fall.
        for (var i = Math.Max(0, changedAt - 100_000); i < Math.Min(bytes.Length, changedAt + 100_000); i++)
        {
            bytes[i] ^= 0xFF;
        }

        File.WriteAllBytes(b, bytes);

        Assert.NotEqual(OptimizeFiles.Print(a), OptimizeFiles.Print(b));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2_999_999)]
    public void Print_OfAFileTooBigToReadWhole_SeesItsVeryFirstAndLastByte(int changedAt)
    {
        var bytes = Enumerable.Range(0, 3_000_000).Select(i => (byte)(i % 251)).ToArray();
        var a = Path.Combine(Library.Base, "a.bin");
        var b = Path.Combine(Library.Base, "b.bin");
        File.WriteAllBytes(a, bytes);
        bytes[changedAt] ^= 0xFF;
        File.WriteAllBytes(b, bytes);

        Assert.NotEqual(OptimizeFiles.Print(a), OptimizeFiles.Print(b));
    }

    [Fact]
    public void Flush_WritesThroughAFileThatMayOnlyBeRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Library.Film(1000);
        File.SetUnixFileMode(path, UnixFileMode.UserRead);

        Assert.True(OptimizeFiles.Flush(path));
    }

    [Fact]
    public void IsPartOf_ReadsThePartToItsEnd_NotOnlyItsTwoEnds()
    {
        var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();
        var whole = Path.Combine(Library.Base, "whole.bin");
        var part = Path.Combine(Library.Base, "part.bin");
        File.WriteAllBytes(whole, bytes);
        var other = bytes[..200_000];
        other[100_000] ^= 0xFF;
        File.WriteAllBytes(part, other);

        Assert.False(OptimizeFiles.IsPartOf(part, whole));
        Assert.False(OptimizeFiles.IsPartOf(whole, whole, orAll: true));
    }

    [Fact]
    public async Task ASwap_RecordsBothFilesFingerprints()
    {
        _h.Film();

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var record = _h.Journal.All().Single();
        Assert.Equal(OptimizeState.Done, record.State);
        Assert.Equal(OptimizeFiles.Print(record.Original!), record.SourcePrint);
        Assert.Equal(OptimizeFiles.Print(record.Final), record.OptimizedPrint);
        Assert.NotNull(record.SourcePrint);
        Assert.NotEqual(record.SourcePrint, record.OptimizedPrint);
    }

    [Fact]
    public void Recover_DoesNotTakeAnotherFileOfTheNewFilesSizeForIt()
    {
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), source, plan.Work);
        Aside(plan);
        TempLibrary.Write(plan.Final, 400, (byte)'X');

        var settled = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("doesn't recognize", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.True(File.Exists(plan.Work));
    }

    [Fact]
    public void AnotherFileOfTheOriginalsSize_WhereTheOriginalWasKept_IsNotPutBack_Deleted_OrTakenBack()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Original!, 1000, (byte)'X');

        Assert.Contains("isn't the original", OptimizeFiles.Undo(record).Problem, StringComparison.Ordinal);
        Assert.Contains("isn't the original", OptimizeFiles.DeleteOriginal(record), StringComparison.Ordinal);
        var deleted = record with { OriginalDeletedAt = TestData.Now };
        Assert.Equal(deleted, OptimizeFiles.Reconcile(deleted, TestData.Now));

        Assert.Equal((byte)'X', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void AnotherFileOfTheNewFilesSize_InItsPlace_KeepsTheOriginalFromBeingDeleted()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 400, (byte)'X');

        Assert.Contains("changed", OptimizeFiles.DeleteOriginal(record), StringComparison.Ordinal);
        Assert.Contains("changed", OptimizeFiles.Undo(record).Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    // Moves between disks.
    [Fact]
    public void AMoveBetweenDisks_IsACopy_ThatLeavesNothingBehind()
    {
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        OptimizeFiles.RenameForTests.Value = (_, _) => throw new IOException("Invalid cross-device link");

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);

        Assert.True(result.Placed);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal(1000, new FileInfo(plan.Original!).Length);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.False(File.Exists(plan.Work));
    }

    [Fact]
    public void AMoveBetweenDisks_NeverCopiesOverAFileThatTurnedUp()
    {
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        OptimizeFiles.RenameForTests.Value = (_, to) =>
        {
            TempLibrary.Write(to, 300, (byte)'X');
            throw new IOException("Invalid cross-device link");
        };

        var result = OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400);

        Assert.False(result.Placed || result.Stranded);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.Equal(1000, new FileInfo(source).Length);
    }

    // What a move that was cut off leaves, found at the next run.
    [Theory]
    [InlineData(300)]
    [InlineData(1000)]
    public void Recover_WithTheOriginalStillInPlace_ClearsTheCopyOfItLeftAside(int copied)
    {
        // The power went while the original was being copied aside, or just after, before the first was taken away.
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), source, plan.Work);
        TempLibrary.Write(plan.Original!, copied, (byte)'O');

        var settled = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.True(settled.Retry);
        Assert.False(File.Exists(plan.Original));
        Assert.Equal(1000, new FileInfo(source).Length);
    }

    [Fact]
    public void Recover_WithTheOriginalStillInPlace_LeavesAnotherFileThatIsAside()
    {
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), source, plan.Work);
        TempLibrary.Write(plan.Original!, 1000, (byte)'X');

        var settled = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void Recover_FinishesPuttingTheOriginalBack_WhenThatWasCutOffPartWay()
    {
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), source, plan.Work);
        Aside(plan);
        TempLibrary.Write(source, 300, (byte)'O');

        var settled = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Failed, settled.State);
        Assert.Contains("put back", settled.Reason, StringComparison.Ordinal);
        Assert.Equal(1000, new FileInfo(source).Length);
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void AWorkFile_IsNotDeletedThroughAFolderThatBecameALinkWhileItWasBeingWritten()
    {
        var plan = Library.Plan(Library.Film(1000), 400);
        var work = Path.GetDirectoryName(plan.Work)!;
        var elsewhere = Path.Combine(Library.Base, "elsewhere");
        Directory.Move(work, elsewhere);
        Directory.CreateSymbolicLink(work, elsewhere);

        OptimizeFiles.DiscardWork(plan);

        Assert.Single(Directory.EnumerateFiles(elsewhere));
    }

    // Undo.
    [Fact]
    public void Undo_IsPutOnRecord_OnceItsChecksPass_AndBeforeAFileMoves()
    {
        var (record, plan) = Optimized();
        var seen = false;

        var outcome = OptimizeFiles.Undo(record, () =>
        {
            seen = TempLibrary.First(plan.Final) == (byte)'N' && File.Exists(plan.Original);
            return true;
        });

        Assert.Null(outcome.Problem);
        Assert.True(seen);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void Undo_ThatCannotBePutOnRecord_MovesNothing()
    {
        var (record, plan) = Optimized();

        var outcome = OptimizeFiles.Undo(record, () => false);

        Assert.Contains("nothing was changed", outcome.Problem, StringComparison.Ordinal);
        Assert.False(outcome.Open);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void Undo_ThatWouldBeRefused_IsNeverPutOnRecord()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 700, (byte)'U');
        var began = false;

        var outcome = OptimizeFiles.Undo(record, () => began = true);

        Assert.NotNull(outcome.Problem);
        Assert.False(began);
    }

    [Fact]
    public void AnUndo_WhoseMovesBothFail_StaysOpen_AndRecoveryCarriesItThrough()
    {
        var (record, plan) = Optimized();
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            // The optimized file steps aside; then the share drops.
            if (++moves > 1)
            {
                throw new IOException("The network path was not found.");
            }

            File.Move(from, to);
        };

        var outcome = OptimizeFiles.Undo(record, () => true);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.True(outcome.Open);
        Assert.False(File.Exists(plan.Source));
        Assert.Equal((byte)'N', TempLibrary.First(OptimizeFiles.UndoAside(record)));

        var settled = OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now);

        Assert.Equal(OptimizeState.Undone, settled.State);
        Assert.False(settled.Undoing);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(OptimizeFiles.UndoAside(record)));
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void AnUndo_WhoseOriginalCannotGoBack_ReturnsTheOptimizedFile_AndIsNotLeftOpen()
    {
        var (record, plan) = Optimized();
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (OptimizePaths.Same(from, plan.Original!))
            {
                throw new IOException("No space left on device.");
            }

            File.Move(from, to);
        };

        var outcome = OptimizeFiles.Undo(record, () => true);

        Assert.Contains("couldn't be moved back", outcome.Problem, StringComparison.Ordinal);
        Assert.False(outcome.Open);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void RecoverUndo_ClearsPartOfTheOriginalThatACutOffMoveBackLeft_EvenAtTheNewFilesSize()
    {
        // The optimized file is aside; the copy back stopped at exactly as many bytes as the optimized file has.
        var (done, plan) = Optimized();
        var record = Printed(done, plan.Original!, plan.Final) with { Undoing = true };
        var aside = OptimizeFiles.UndoAside(record);
        File.Move(plan.Final, aside);
        TempLibrary.Write(plan.Source, 400, (byte)'O');

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.Equal(OptimizeState.Undone, settled.State);
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(aside));
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void RecoverUndo_WithTheOriginalHome_ClearsWhatTheUndoLeft()
    {
        // The copy back finished; Jellyfin stopped before the first was taken away and the optimized file deleted.
        var (done, plan) = Optimized();
        var record = Printed(done, plan.Original!, plan.Final) with { Undoing = true };
        var aside = OptimizeFiles.UndoAside(record);
        File.Move(plan.Final, aside);
        File.Copy(plan.Original!, plan.Source);

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.Equal(OptimizeState.Undone, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(aside));
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void AnUndo_WhoseMoveBackWentThroughButReportedAnError_CarriesOn()
    {
        var (record, plan) = Optimized();
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            File.Move(from, to);
            if (OptimizePaths.Same(from, plan.Original!))
            {
                throw new IOException("The semaphore timeout period has expired.");
            }
        };

        var outcome = OptimizeFiles.Undo(record, () => true);

        Assert.Null(outcome.Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(OptimizeFiles.UndoAside(record)));
    }

    [Fact]
    public void RecoverUndo_ClearsPartOfTheOptimizedFile_LeftWhereReturningItWasCutOff()
    {
        // The original couldn't go back, and the power went while the optimized file was being copied back in.
        var (done, plan) = Optimized();
        var record = Printed(done, plan.Original!, plan.Final) with { Undoing = true };
        var aside = OptimizeFiles.UndoAside(record);
        File.Move(plan.Final, aside);
        TempLibrary.Write(plan.Final, 150, (byte)'N');

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.Equal(OptimizeState.Undone, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(aside));
    }

    [Fact]
    public void RecoverUndo_ClearsPartOfTheOptimizedFile_AtAPathOfItsOwn()
    {
        var source = Library.Film(1000, extension: ".avi");
        var plan = Library.Plan(source, 400);
        Assert.False(OptimizePaths.Same(plan.Final, plan.Source));
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Done), source, plan.Work) with { Undoing = true };
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var aside = OptimizeFiles.UndoAside(record);
        File.Move(plan.Final, aside);
        TempLibrary.Write(plan.Final, 150, (byte)'N');

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.Equal(OptimizeState.Undone, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(plan.Final));
        Assert.False(File.Exists(aside));
    }

    [Fact]
    public void Recover_IntoAnotherFolder_StaysOpen_WhileTheFileThereCannotBeRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400, Library.InFolder);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), source, plan.Work);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
        File.Copy(plan.Work, plan.Final);
        File.SetUnixFileMode(plan.Final, UnixFileMode.None);

        var settled = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("couldn't read", settled.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(plan.Final));
        Assert.True(File.Exists(plan.Work));
    }

    [Fact]
    public async Task AWorkFolderMadeALinkBetweenTwoTries_EndsTheFile_BeforeTheSecondWritesThroughIt()
    {
        var film = _h.Film();
        _h.Host.HardwareAcceleration = "nvenc";
        var work = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(film.Path!)!)!, OptimizePaths.HiddenFolder, "work");
        var elsewhere = Path.Combine(Library.Base, "elsewhere");
        _h.Tools.EncoderWorks = encoder =>
        {
            if (encoder != "hevc_nvenc")
            {
                return true;
            }

            Directory.Move(work, elsewhere);
            Directory.CreateSymbolicLink(work, elsewhere);
            return false;
        };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Equal(["hevc_nvenc"], _h.Tools.Encodes);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Empty(Directory.EnumerateFiles(elsewhere));
    }

    [Fact]
    public void AnUndo_ThatCannotSetTheOptimizedFileAside_ChangesNothing_AndIsNotLeftOpen()
    {
        var (record, plan) = Optimized();
        OptimizeFiles.MoveForTests.Value = (_, _) => throw new IOException("Read-only file system.");

        var outcome = OptimizeFiles.Undo(record, () => true);

        Assert.Contains("nothing was changed", outcome.Problem, StringComparison.Ordinal);
        Assert.False(outcome.Open);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void AnUndo_WhoseFirstMoveWentThroughButReportedAnError_CarriesOn()
    {
        var (record, plan) = Optimized();
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            File.Move(from, to);
            if (++moves == 1)
            {
                throw new IOException("The network path was not found.");
            }
        };

        var outcome = OptimizeFiles.Undo(record, () => true);

        Assert.Null(outcome.Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(plan.Original));
        Assert.False(File.Exists(OptimizeFiles.UndoAside(record)));
    }

    [Fact]
    public void AnUndo_ThatCannotTellWhereTheOptimizedFileWent_StaysOpen_AndIsNeverCalledUnchanged()
    {
        var (record, plan) = Optimized();
        var lost = Path.Combine(Path.GetDirectoryName(plan.Original!)!, "lost.mkv");
        OptimizeFiles.MoveForTests.Value = (from, _) =>
        {
            File.Move(from, lost);
            throw new IOException("The network path was not found.");
        };

        var outcome = OptimizeFiles.Undo(record, () => true);

        Assert.True(outcome.Open);
        Assert.DoesNotContain("nothing was changed", outcome.Problem, StringComparison.Ordinal);
        Assert.Contains(plan.Original!, outcome.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(lost));
    }

    [Fact]
    public void RecoverUndo_ThatClosesWithoutPuttingTheOriginalBack_SaysWhyOnTheResult()
    {
        var (done, plan) = Optimized();
        var record = Printed(done, plan.Original!, plan.Final) with { Undoing = true };
        OptimizeFiles.MoveForTests.Value = (_, _) => throw new IOException("Read-only file system.");

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.Equal((OptimizeState.Done, false), (settled.State, settled.Undoing));
        Assert.Contains("Read-only file system", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void RecoverUndo_WithAFileInTheWayOfTheOriginal_LeavesTheOptimizedFileInItsPlace()
    {
        var source = Library.Film(1000, extension: ".avi");
        var plan = Library.Plan(source, 400);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Done), source, plan.Work) with { Undoing = true };
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        TempLibrary.Write(plan.Source, 300, (byte)'X');

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.True(settled.Undoing);
        Assert.Contains("doesn't recognize", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'X', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(OptimizeFiles.UndoAside(record)));
    }

    [Fact]
    public void RecoverUndo_LeavesAFileItDoesNotRecognize_AndStaysOpen()
    {
        var (done, plan) = Optimized();
        var record = Printed(done, plan.Original!, plan.Final) with { Undoing = true };
        File.Move(plan.Final, OptimizeFiles.UndoAside(record));
        TempLibrary.Write(plan.Source, 300, (byte)'X');

        var settled = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.True(settled.Undoing);
        Assert.Contains("doesn't recognize", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Source));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.True(File.Exists(OptimizeFiles.UndoAside(record)));
    }

    [Fact]
    public async Task TheService_RecordsAnUndoBeforeItMovesAFile_AndRefusesWhenItCannot()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var id = _h.Journal.All().Single().Id;
        _h.Journal.Fails = r => r.Undoing;

        var (_, refused) = _h.Service.Undo(id);

        Assert.Contains("nothing was changed", refused, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal(OptimizeState.Done, _h.Journal.All().Single().State);

        _h.Journal.Fails = null;
        _h.Journal.Saves.Clear();
        Assert.Null(_h.Service.Undo(id).Problem);

        Assert.Equal([(OptimizeState.Done, true), (OptimizeState.Undone, false)], _h.Journal.Saves.Select(r => (r.State, r.Undoing)));
    }

    [Fact]
    public async Task AnUndoThatWasCutOff_IsCountedAsInterrupted_KeptFromDeletion_AndFinishedAtTheNextRun_EvenTurnedOff()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (++moves > 1)
            {
                throw new IOException("The network path was not found.");
            }

            File.Move(from, to);
        };

        var (_, problem) = _h.Service.Undo(record.Id);
        OptimizeFiles.MoveForTests.Value = null;

        Assert.Contains("finished at the next run", problem, StringComparison.Ordinal);
        Assert.True(_h.Journal.All().Single().Undoing);
        Assert.Equal(1, _h.Service.Status().Totals.Interrupted);
        Assert.Equal(0, _h.Service.Status().Totals.OriginalsKept);
        Assert.Equal((0, 0L), (_h.Service.Status().Totals.Files, _h.Service.Status().Totals.Saved));
        var row = _h.Service.Status().Recent.Single();
        Assert.Equal(("Swapping", true, true), (row.State, row.CanUndo, row.OriginalKept));
        Assert.Equal(0, _h.Service.DeleteOriginals(record.Id)!.Deleted);
        Assert.True(File.Exists(record.Original));

        _h.Config = new PluginConfiguration { OptimizeEnabled = false };
        await _h.Service.RunAsync(_progress, CancellationToken.None);

        var settled = _h.Journal.All().Single();
        Assert.Equal((OptimizeState.Undone, false), (settled.State, settled.Undoing));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(1000, new FileInfo(film.Path!).Length);
        Assert.Equal(0, _h.Service.Status().Totals.Interrupted);
        Assert.Single(_h.Tools.Encodes);
    }

    [Fact]
    public async Task AnUndoThatWasCutOff_CanBePressedAgain_AndIsCarriedThrough()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        _h.Journal.Save(record with { Undoing = true });
        File.Move(record.Final, OptimizeFiles.UndoAside(record));

        var (found, problem) = _h.Service.Undo(record.Id);

        Assert.True(found);
        Assert.Null(problem);
        Assert.Equal(OptimizeState.Undone, _h.Journal.All().Single().State);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    // A file that was since replaced in the library.
    [Fact]
    public void Replaced_IsAnotherReadableFileWhereTheOptimizedOneWas()
    {
        var (record, plan) = Optimized();
        Assert.False(OptimizeFiles.Replaced(record));

        // The same size, other bytes: an edit in place.
        TempLibrary.Write(plan.Final, 400, (byte)'U');
        Assert.True(OptimizeFiles.Replaced(record));

        TempLibrary.Write(plan.Final, 700, (byte)'U');
        Assert.True(OptimizeFiles.Replaced(record));
        Assert.False(OptimizeFiles.Replaced(record with { Undoing = true }));
        Assert.False(OptimizeFiles.Replaced(record with { State = OptimizeState.Swapping }));

        // Empty or gone is not a replacement: the original may be the only copy.
        TempLibrary.Write(plan.Final, 0);
        Assert.False(OptimizeFiles.Replaced(record));
        File.Delete(plan.Final);
        Assert.False(OptimizeFiles.Replaced(record));
    }

    [Fact]
    public void Replaced_IsNotSaidOfAFileThatCannotBeRead()
    {
        // Someone with every right (root) can read it all the same.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 700, (byte)'U');
        File.SetUnixFileMode(plan.Final, UnixFileMode.None);

        Assert.False(OptimizeFiles.Replaced(record));
        Assert.NotNull(OptimizeFiles.DeleteOriginal(record, "anything"));
        Assert.True(File.Exists(plan.Original));
    }

    [Fact]
    public void Replaced_IsNotSaidOfALink_WhichMayLeadToTheOriginalItself()
    {
        var (record, plan) = Optimized();
        File.Delete(plan.Final);
        File.CreateSymbolicLink(plan.Final, plan.Original!);

        Assert.Null(OptimizeFiles.ReplacedBy(record));
        Assert.NotNull(OptimizeFiles.DeleteOriginal(record, OptimizeFiles.Print(plan.Original!)));
        Assert.True(File.Exists(plan.Original));
    }

    [Fact]
    public void Replaced_IsNotSaidOfAFileReachedThroughALinkedFolder_WhichMayBeTheOriginalsOwn()
    {
        // The title's folder swapped for a link to where its original is kept: the "file in the library" is the
        // original itself, and deleting the original would take the only copy.
        var (record, plan) = Optimized();
        var folder = Path.GetDirectoryName(plan.Final)!;
        var before = OptimizeFiles.Print(plan.Original!);
        Directory.Delete(folder, true);
        Directory.CreateSymbolicLink(folder, Path.GetDirectoryName(plan.Original!)!);
        Assert.True(File.Exists(plan.Final));

        Assert.Null(OptimizeFiles.ReplacedBy(record));
        Assert.NotNull(OptimizeFiles.DeleteOriginal(record, before));
        Assert.True(File.Exists(plan.Original));

        // And a linked folder that leads to some other file is still not vouched for.
        Directory.Delete(folder);
        var elsewhere = Path.Combine(Library.Root, "elsewhere");
        TempLibrary.Write(Path.Combine(elsewhere, Path.GetFileName(plan.Final)), 700, (byte)'U');
        Directory.CreateSymbolicLink(folder, elsewhere);
        Assert.Null(OptimizeFiles.ReplacedBy(record));
    }

    [Fact]
    public void ASwapCutOff_IsNotSettled_WhenTheTitlesFolderWasMadeALinkToWhereItsOriginalIsKept()
    {
        // The original is aside and the new file never arrived. The title's folder is then swapped for a link to the
        // folder the original is kept in: "the original in the library" and "its copy aside" are one file, and
        // clearing the copy away would delete the only one there is.
        var (record, plan) = Optimized();
        File.Move(plan.Final, plan.Work);
        var folder = Path.GetDirectoryName(plan.Source)!;
        Directory.Delete(folder, true);
        Directory.CreateSymbolicLink(folder, Path.GetDirectoryName(plan.Original!)!);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));

        var settled = OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.True(File.Exists(plan.Work));

        // A real folder again, and the next look puts the original back.
        Directory.Delete(folder);
        Directory.CreateDirectory(folder);
        var again = OptimizeFiles.Recover(settled, TestData.Now);
        Assert.Equal(OptimizeState.Failed, again.State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void AnUndoCutOff_IsNotSettled_WhenTheTitlesFolderWasMadeALinkToWhereItsOriginalIsKept()
    {
        var (record, plan) = Optimized();
        var aside = OptimizeFiles.UndoAside(record);
        File.Move(plan.Final, aside);
        var folder = Path.GetDirectoryName(plan.Source)!;
        Directory.Delete(folder, true);
        Directory.CreateSymbolicLink(folder, Path.GetDirectoryName(plan.Original!)!);

        var settled = OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now);

        Assert.Equal((OptimizeState.Done, true), (settled.State, settled.Undoing));
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.True(File.Exists(aside));

        // Asked for afresh it's refused too (what's in the optimized file's place isn't it), with nothing put on record.
        var asked = OptimizeFiles.Undo(record, () => throw new InvalidOperationException("The Undo must not begin."));
        Assert.NotNull(asked.Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACutOffJob_IsNotSettled_WhenTheTitlesFolderWasMadeALinkToLumensWorkFolder(bool undo)
    {
        // Not onto any file of this job's: put "back", the only original would sit in the work folder under its
        // library name, out of the library and among the leftovers.
        var (record, plan) = Optimized();
        File.Move(plan.Final, undo ? OptimizeFiles.UndoAside(record) : plan.Work);
        var folder = Path.GetDirectoryName(plan.Source)!;
        Directory.Delete(folder, true);
        Directory.CreateSymbolicLink(folder, Path.GetDirectoryName(plan.Work)!);

        var settled = undo
            ? OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now)
            : OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal((undo ? OptimizeState.Done : OptimizeState.Swapping, undo), (settled.State, settled.Undoing));
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal(1000, new FileInfo(plan.Original!).Length);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(plan.Work)!, Path.GetFileName(plan.Source))));
        if (undo)
        {
            Assert.NotNull(OptimizeFiles.Undo(record, () => throw new InvalidOperationException("The Undo must not begin.")).Problem);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACutOffJob_IsNotSettled_WhenTheTitlesFolderLeadsIntoAnyFolderOfLumens(bool undo)
    {
        // Another library's work folder: its leftovers are cleared like this one's.
        var (record, plan) = Optimized();
        File.Move(plan.Final, undo ? OptimizeFiles.UndoAside(record) : plan.Work);
        var folder = Path.GetDirectoryName(plan.Source)!;
        Directory.Delete(folder, true);
        var others = Path.Combine(Library.Base, "Shows", OptimizePaths.HiddenFolder, "work");
        Directory.CreateDirectory(others);
        Directory.CreateSymbolicLink(folder, others);

        var settled = undo
            ? OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now)
            : OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal((undo ? OptimizeState.Done : OptimizeState.Swapping, undo), (settled.State, settled.Undoing));
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Empty(Directory.EnumerateFiles(others));
    }

    [Fact]
    public void ACutOffSwap_IsNotSettled_WhenTheTitlesFileInLumensFolderIsItselfALinkBackOut()
    {
        // The title's folder leads into the work folder, and the file there is a link to one outside: followed to
        // its end the path isn't in Lumen's folder, yet the original put "back" would land in it.
        var (record, plan) = Optimized();
        File.Move(plan.Final, plan.Work);
        var folder = Path.GetDirectoryName(plan.Source)!;
        Directory.Delete(folder, true);
        var work = Path.GetDirectoryName(plan.Work)!;
        Directory.CreateSymbolicLink(folder, work);
        var outside = Path.Combine(Library.Base, "outside.mkv");
        File.WriteAllBytes(outside, []);
        File.CreateSymbolicLink(Path.Combine(work, Path.GetFileName(plan.Source)), outside);

        var settled = OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.True(File.Exists(plan.Work));
    }

    [Fact]
    public void ACutOffSwap_IsNotSettled_WhenTheTitlesFileAndTheWorkFileAreLinksToOneFile()
    {
        // Neither path leads into Lumen's folder; they are the same file all the same.
        var (record, plan) = Optimized();
        var outside = Path.Combine(Library.Base, "outside.mkv");
        File.Move(plan.Final, outside);
        File.CreateSymbolicLink(plan.Source, outside);
        File.CreateSymbolicLink(plan.Work, outside);

        var settled = OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("one and the same file", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(outside));
    }

    [Fact]
    public void ACutOffSwap_IsNotSettled_WhenTheTitlesFileIsALinkToLumensFolderItself()
    {
        var (record, plan) = Optimized();
        File.Move(plan.Final, plan.Work);
        File.CreateSymbolicLink(plan.Source, plan.Hidden);

        var settled = OptimizeFiles.Recover(record with { State = OptimizeState.Swapping }, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderNamedLikeLumensAboveTheLibrary_IsNeitherMistakenForLumensNorHidesALinkIntoIt(bool namedInThePathAsWritten)
    {
        // The library is reached through a link, and a folder above it is named like Lumen's: on the side Jellyfin
        // was given, or on the side the link leads to.
        var storage = Path.Combine(Library.Base, namedInThePathAsWritten ? "storage" : OptimizePaths.HiddenFolder, "Films");
        var given = Path.Combine(Library.Base, namedInThePathAsWritten ? OptimizePaths.HiddenFolder : "library", "Films");
        Directory.CreateDirectory(Path.GetDirectoryName(given)!);
        Directory.CreateDirectory(storage);
        Directory.CreateSymbolicLink(given, storage);

        OptimizeRecord Cut(string name, string id)
        {
            var source = Path.Combine(given, name, name + ".mkv");
            TempLibrary.Write(source, 1000, (byte)'O');
            var plan = OptimizePaths.Plan(source, [given], TempLibrary.InLibrary, id)!;
            TempLibrary.Write(plan.Work, 400, (byte)'N');
            var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), source, plan.Work);
            Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
            File.Move(plan.Source, plan.Original!);
            return record;
        }

        // A healthy job there is put right as anywhere else.
        var healthy = Cut("Heat (1995)", "job1");
        var back = OptimizeFiles.Recover(healthy, TestData.Now);
        Assert.Equal(OptimizeState.Failed, back.State);
        Assert.Equal((byte)'O', TempLibrary.First(healthy.Source));

        // One whose folder was made a link into Lumen's work folder is not.
        var linked = Cut("Ronin (1998)", "job2");
        var folder = Path.GetDirectoryName(linked.Source)!;
        Directory.Delete(folder, true);
        Directory.CreateSymbolicLink(folder, Path.GetDirectoryName(linked.Work)!);

        var settled = OptimizeFiles.Recover(linked, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, settled.State);
        Assert.Contains("leads into one of Lumen's own folders", settled.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(linked.Original!));
    }

    [Fact]
    public void ALeftover_IsNeverAFileReachedAgainThroughALink()
    {
        // The same check where it's asked: a file is not "a whole copy" of itself under another name.
        var source = Library.Film(1000);
        var folder = Path.GetDirectoryName(source)!;
        var alias = Path.Combine(Library.Root, "alias");
        Directory.CreateSymbolicLink(alias, folder);
        var through = Path.Combine(alias, Path.GetFileName(source));
        var link = Path.Combine(Library.Root, "link.mkv");
        File.CreateSymbolicLink(link, source);
        var copy = Path.Combine(Library.Root, "copy.mkv");
        File.Copy(source, copy);

        Assert.False(OptimizeFiles.IsPartOf(through, source, orAll: true));
        Assert.False(OptimizeFiles.IsPartOf(link, source, orAll: true));
        Assert.True(OptimizeFiles.IsPartOf(copy, source, orAll: true));
        Assert.Equal(OptimizeFiles.RealPath(source), OptimizeFiles.RealPath(through));
        Assert.Equal(OptimizeFiles.RealPath(source), OptimizeFiles.RealPath(link));
    }

    [Fact]
    public void Replaced_IsNotSaidOfTheOriginalsOwnBytes_PutBackWhereTheOptimizedFileWas()
    {
        var (record, plan) = Optimized();

        // A hard link to it reads the same as a copy, and deleting the original then frees nothing.
        File.Copy(plan.Original!, plan.Final, true);

        Assert.Null(OptimizeFiles.ReplacedBy(record));
        Assert.NotNull(OptimizeFiles.DeleteOriginal(record, OptimizeFiles.Print(plan.Final)));
        Assert.True(File.Exists(plan.Original));
    }

    [Fact]
    public void Replaced_IsNotSaidOfAFileOfTheRightSize_WhenNoFingerprintWasEverTaken()
    {
        var (printed, plan) = Optimized();
        var record = printed with { OptimizedPrint = null };
        TempLibrary.Write(plan.Final, 400, (byte)'U');

        Assert.False(OptimizeFiles.Replaced(record));

        TempLibrary.Write(plan.Final, 700, (byte)'U');
        Assert.True(OptimizeFiles.Replaced(record));
    }

    [Fact]
    public void AFilePutInTheOriginalsPlace_WhileTheReplacedFileIsBeingRead_IsNotDeleted()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 700, (byte)'U');
        var seen = OptimizeFiles.ReplacedBy(record)!;
        OptimizeFiles.PrintedForTests.Value = path =>
        {
            if (path == plan.Final)
            {
                TempLibrary.Write(plan.Original!, 800, (byte)'X');
            }
        };
        try
        {
            Assert.Contains("isn't the original", OptimizeFiles.DeleteOriginal(record, seen), StringComparison.Ordinal);
        }
        finally
        {
            OptimizeFiles.PrintedForTests.Value = null;
        }

        Assert.Equal((byte)'X', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void TheOriginalOfAFileSinceReplaced_GoesOnlyForTheFileTheAdminWasShown_AndOnlyIfItIsStillTheOriginal()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 700, (byte)'U');
        var seen = OptimizeFiles.ReplacedBy(record)!;

        Assert.NotNull(OptimizeFiles.DeleteOriginal(record));
        Assert.True(File.Exists(plan.Original));

        // The kept file is something else now, same size or not; or there's no fingerprint to know it by.
        TempLibrary.Write(plan.Original!, 1000, (byte)'X');
        Assert.Contains("isn't the original", OptimizeFiles.DeleteOriginal(record, seen), StringComparison.Ordinal);
        TempLibrary.Write(plan.Original!, 1000, (byte)'O');
        Assert.Contains("isn't the original", OptimizeFiles.DeleteOriginal(record with { SourcePrint = null }, seen), StringComparison.Ordinal);

        // The library's file changed again after the admin looked.
        TempLibrary.Write(plan.Final, 700, (byte)'V');
        Assert.Contains("changed again", OptimizeFiles.DeleteOriginal(record, seen), StringComparison.Ordinal);
        Assert.True(File.Exists(plan.Original));

        TempLibrary.Write(plan.Final, 700, (byte)'U');
        Assert.Null(OptimizeFiles.DeleteOriginal(record, seen));
        Assert.False(File.Exists(plan.Original));
        Assert.Equal((byte)'U', TempLibrary.First(plan.Final));
    }

    [Fact]
    public void AgreeingToReplacedOnes_DoesNotDeleteAnOriginalWhoseOptimizedFileIsStillInPlace()
    {
        var (record, plan) = Optimized();

        Assert.Contains("no other file", OptimizeFiles.DeleteOriginal(record, OptimizeFiles.Print(plan.Final)), StringComparison.Ordinal);
        Assert.True(File.Exists(plan.Original));
    }

    [Fact]
    public void Undo_OfAFileSinceReplaced_SaysTheOriginalIsStillKept_AndTouchesNothing()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 700, (byte)'U');

        var outcome = OptimizeFiles.Undo(record, () => true);

        Assert.Contains("replaced or changed", outcome.Problem, StringComparison.Ordinal);
        Assert.Contains("The original is still kept", outcome.Problem, StringComparison.Ordinal);
        Assert.Contains("Delete kept originals", outcome.Problem, StringComparison.Ordinal);
        Assert.False(outcome.Open);
        Assert.Equal((byte)'U', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
    }

    [Fact]
    public void Undo_DoesNotPromiseADelete_ThatWouldBeRefused()
    {
        // Nothing readable there, or no original kept any more: "Delete kept originals" wouldn't remove it.
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 0);
        Assert.DoesNotContain("Delete kept originals", OptimizeFiles.Undo(record, () => true).Problem, StringComparison.Ordinal);

        // On record as deleted, though the file is still there.
        TempLibrary.Write(plan.Final, 700, (byte)'U');
        Assert.Contains("Delete kept originals", OptimizeFiles.Undo(record, () => true).Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("Delete kept originals", OptimizeFiles.Undo(record with { OriginalDeletedAt = TestData.Now }, () => true).Problem, StringComparison.Ordinal);

        File.Delete(plan.Original!);
        Assert.DoesNotContain("Delete kept originals", OptimizeFiles.Undo(record, () => true).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Reconcile_SeesAnOriginalRemovedByHand_OnceItsFileWasReplaced()
    {
        var (record, plan) = Optimized();
        TempLibrary.Write(plan.Final, 700, (byte)'U');
        Assert.Null(OptimizeFiles.Reconcile(record, TestData.Now).OriginalDeletedAt);

        File.Delete(plan.Original!);

        Assert.Equal(TestData.Now, OptimizeFiles.Reconcile(record, TestData.Now).OriginalDeletedAt);
    }

    // Records and the off switch.
    [Fact]
    public async Task WithTheOptimizerOff_ARunStillTakesBackAnOriginalWronglyOnRecordAsDeleted_AndTouchesNoFile()
    {
        var film = _h.Film();
        await _h.Service.RunAsync(_progress, CancellationToken.None);
        var record = _h.Journal.All().Single();
        _h.Journal.Save(record with { OriginalDeletedAt = TestData.Now });
        Assert.False(_h.Service.Status().Recent.Single().CanUndo);
        _h.Config = new PluginConfiguration { OptimizeEnabled = false };

        await _h.Service.RunAsync(_progress, CancellationToken.None);

        Assert.Null(_h.Journal.All().Single().OriginalDeletedAt);
        Assert.True(_h.Service.Status().Recent.Single().CanUndo);
        Assert.False(_h.Service.Status().Running);
        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
    }

    [Fact]
    public void Undo_PutsBackAFileThatTookTheOptimizedFilesPlace_AsItBegan()
    {
        // Another program's file, of the same size, put there between Undo's look at the optimized file and its move
        // aside: what's set aside is deleted at the end of an Undo, and this isn't Lumen's to delete.
        var (record, plan) = Optimized();
        var first = true;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (first && OptimizePaths.Same(from, plan.Final))
            {
                first = false;
                TempLibrary.Write(from, 400, (byte)'X');
            }

            File.Move(from, to);
        };

        var outcome = OptimizeFiles.Undo(record);

        Assert.Contains("was replaced as the Undo began", outcome.Problem, StringComparison.Ordinal);
        Assert.False(outcome.Open);
        Assert.Equal((byte)'X', TempLibrary.First(plan.Final));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.False(File.Exists(OptimizeFiles.UndoAside(record)));
    }

    [Fact]
    public void AFileSetAsideForAnUndo_ThatIsNotTheOptimizedOne_IsKept_UntilSomeoneMovesIt()
    {
        // The same file arriving, and the move back failing as well (or Jellyfin stopping before it): it's in Lumen's
        // folder now, under the name of something Lumen deletes. No later run takes it for that.
        var (record, plan) = Optimized();
        var aside = OptimizeFiles.UndoAside(record);
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (++moves == 1)
            {
                TempLibrary.Write(from, 400, (byte)'X');
                File.Move(from, to);
                return;
            }

            throw new IOException("The network path was not found.");
        };

        var outcome = OptimizeFiles.Undo(record);

        Assert.True(outcome.Open);
        Assert.Contains(aside, outcome.Problem, StringComparison.Ordinal);
        Assert.Contains("doesn't recognize", outcome.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(aside));

        // The next run, with moves working again: nothing is put back and nothing deleted while it's there.
        OptimizeFiles.MoveForTests.Value = null;
        var open = OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now);

        Assert.True(open.Undoing);
        Assert.Contains("doesn't recognize", open.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'X', TempLibrary.First(aside));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.False(File.Exists(plan.Source));

        // Nor with the original put back by hand meanwhile: it still isn't Lumen's to delete.
        File.Copy(plan.Original!, plan.Source);
        Assert.True(OptimizeFiles.RecoverUndo(open, TestData.Now).Undoing);
        Assert.Equal((byte)'X', TempLibrary.First(aside));
        File.Delete(plan.Source);

        // Moved as the message says (into the title's folder, under a name of its own), the Undo is finished.
        Assert.Contains($"into {Path.GetDirectoryName(plan.Source)} under a name other than {Path.GetFileName(plan.Source)}", open.Reason, StringComparison.Ordinal);
        Assert.Contains($"safe at {plan.Original}", open.Reason, StringComparison.Ordinal);
        File.Move(aside, Path.Combine(Path.GetDirectoryName(plan.Source)!, "Heat (1995) - 1080p.mkv"));
        Assert.Equal(OptimizeState.Undone, OptimizeFiles.RecoverUndo(open, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    private static OptimizeRecord Printed(OptimizeRecord record, string original, string optimized) =>
        record with { SourcePrint = OptimizeFiles.Print(original), OptimizedPrint = OptimizeFiles.Print(optimized) };

    private static void Aside(OptimizePlan plan)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Move(plan.Source, plan.Original!);
    }

    /// <summary>A film optimized from 1000 to 400 bytes, as a finished job leaves it, fingerprints and all.</summary>
    private (OptimizeRecord Record, OptimizePlan Plan) Optimized()
    {
        var source = Library.Film(1000);
        var plan = Library.Plan(source, 400);
        var record = Printed(OptimizeFilesTests.Record(plan, OptimizeState.Done), source, plan.Work);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        return (record, plan);
    }
}
