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
