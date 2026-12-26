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
    private static readonly OptimizeDrive Big = new("ext4", 4_000_000_000_000);
    private readonly TempLibrary _library = new();

    public void Dispose()
    {
        OptimizeFiles.MoveForTests.Value = null;
        OptimizeFiles.FlushForTests.Value = null;
        OptimizeFiles.DrivesForTests.Value = null;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recover_KeepsTheWorkFile_UntilTheCopyOfItInPlaceIsOnTheDisk(bool replacing)
    {
        // As a move between two disks leaves things when Jellyfin stops just as the copy ends: the new file whole in
        // its place, perhaps only in memory, and the work file not yet taken away.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, replacing ? null : _library.InFolder);
        if (replacing)
        {
            Aside(plan);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
        File.Copy(plan.Work, plan.Final);
        var open = OptimizeFilesTests.Record(plan, OptimizeState.Swapping);
        var asked = new List<string>();
        OptimizeFiles.FlushForTests.Value = path =>
        {
            asked.Add(path);
            return false;
        };

        var waiting = OptimizeFiles.Recover(open, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains(plan.Work, waiting.Reason, StringComparison.Ordinal);
        Assert.Equal([plan.Final], asked);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));

        OptimizeFiles.FlushForTests.Value = _ => true;
        var settled = OptimizeFiles.Recover(waiting, TestData.Now);

        Assert.Equal((OptimizeState.Done, null), (settled.State, settled.Reason));
        Assert.False(File.Exists(plan.Work));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Recover_KeepsBothFiles_WhenTheOneInPlaceIsNotTheWorkFileAllTheWayThrough(bool replacing, bool keepTheOneInPlace)
    {
        // As a power cut can leave a copy between two disks: its full length, with a stretch that never reached the
        // disk, between the blocks a fingerprint samples.
        const int Size = 3 * 1024 * 1024;
        var source = _library.Film(1000);
        var plan = _library.Plan(source, Size, replacing ? null : _library.InFolder);
        if (replacing)
        {
            Aside(plan);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
        File.Copy(plan.Work, plan.Final);
        using (var damaged = new FileStream(plan.Final, FileMode.Open, FileAccess.Write))
        {
            damaged.Position = 80_000;
            damaged.WriteByte(0);
        }

        Assert.Equal(OptimizeFiles.Print(plan.Work), OptimizeFiles.Print(plan.Final));
        var open = OptimizeFilesTests.Record(plan, OptimizeState.Swapping, optimizedSize: Size) with { OptimizedPrint = OptimizeFiles.Print(plan.Work) };
        OptimizeFiles.FlushForTests.Value = _ => true;

        var waiting = OptimizeFiles.Recover(open, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains("isn't the same all the way through", waiting.Reason, StringComparison.Ordinal);

        // Which to delete in doubt is said only where it's safe: a file replaced in the library has its original kept.
        Assert.Equal(replacing, waiting.Reason!.Contains($"delete the one at {plan.Final}", StringComparison.Ordinal));
        Assert.Equal(!replacing, waiting.Reason.Contains("keep both until you can", StringComparison.Ordinal));
        Assert.True(File.Exists(plan.Work));
        Assert.True(File.Exists(plan.Final));
        Assert.Equal(waiting, OptimizeFiles.Recover(waiting, TestData.Now));

        // The admin takes one away, and the next run settles it.
        File.Delete(keepTheOneInPlace ? plan.Work : plan.Final);
        var settled = OptimizeFiles.Recover(waiting, TestData.Now);

        if (keepTheOneInPlace)
        {
            Assert.Equal((OptimizeState.Done, null), (settled.State, settled.Reason));
            Assert.True(File.Exists(plan.Final));
        }
        else
        {
            Assert.Equal((OptimizeState.Failed, true), (settled.State, settled.Retry));
            Assert.False(File.Exists(plan.Work));
            Assert.Equal((byte)'O', TempLibrary.First(source));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recover_KeepsBothFiles_WhenTheWorkFileOnlyStartsWithTheOneInPlace(bool replacing)
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 401, replacing ? null : _library.InFolder);
        if (replacing)
        {
            Aside(plan);
        }

        TempLibrary.Write(plan.Final, 400, (byte)'N');
        OptimizeFiles.FlushForTests.Value = _ => true;

        var waiting = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains("isn't the same all the way through", waiting.Reason, StringComparison.Ordinal);
        Assert.Equal(401, new FileInfo(plan.Work).Length);
        Assert.Equal(400, new FileInfo(plan.Final).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recover_WithNoWorkFileLeft_HasNothingToWaitFor(bool replacing)
    {
        // A rename, or a copy that got as far as taking the work file away: the file in place is the only one.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, replacing ? null : _library.InFolder);
        if (replacing)
        {
            Aside(plan);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
        File.Move(plan.Work, plan.Final);
        OptimizeFiles.FlushForTests.Value = _ => false;

        Assert.Equal(OptimizeState.Done, OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recover_IntoAnotherFolder_KeepsTheWorkFile_WhenTheLibrarysOwnFileIsNoLongerThere(bool another)
    {
        // The library's file went (or became another) between Jellyfin stopping and starting: what Lumen made from it
        // may be all there is of the title.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        TempLibrary.Write(plan.Final, 150, (byte)'N');
        File.Delete(source);
        if (another)
        {
            TempLibrary.Write(source, 700, (byte)'X');
        }

        var open = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);

        Assert.Equal(OptimizeState.Swapping, open.State);
        Assert.Contains(plan.Work, open.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));
        Assert.Equal(400, new FileInfo(plan.Work).Length);
        Assert.Equal(150, new FileInfo(plan.Final).Length);

        // The library's file put back: the job is closed as any other that was cut off, to be tried again.
        TempLibrary.Write(source, 1000, (byte)'O');
        var settled = OptimizeFiles.Recover(open, TestData.Now);

        Assert.Equal((OptimizeState.Failed, true), (settled.State, settled.Retry));
        Assert.False(File.Exists(plan.Work));
        Assert.False(File.Exists(plan.Final));
    }

    [Fact]
    public void Recover_IntoAnotherFolder_IsClosed_OnceTheAdminHasTakenTheKeptWorkFileAway()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        File.Delete(source);
        var open = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);
        Assert.Equal(OptimizeState.Swapping, open.State);

        File.Move(plan.Work, Path.Combine(_library.Base, "rescued.mkv"));

        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(open, TestData.Now).State);
    }

    [Fact]
    public void Recover_IntoAnotherFolder_DoesNotTakeTheWorkFileForGone_WhileItsFolderIsOutOfReach()
    {
        // The drive optimized files go to is offline, an empty folder in its place; the library's file is gone too.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        File.Delete(source);
        var away = Path.Combine(_library.Base, "offline");
        Directory.Move(plan.Hidden, away);
        var open = OptimizeFilesTests.Record(plan, OptimizeState.Swapping);

        var waiting = OptimizeFiles.Recover(open, TestData.Now);

        // Closed here, its work file would be cleared as a leftover once the drive is back. It doesn't say the file
        // is there, which it can't see.
        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains("can't be seen now", waiting.Reason, StringComparison.Ordinal);

        Directory.Move(away, plan.Hidden);
        var back = OptimizeFiles.Recover(waiting, TestData.Now);
        Assert.Equal(OptimizeState.Swapping, back.State);
        Assert.Contains("is kept at", back.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));
    }

    [Fact]
    public void Recover_IntoAnotherFolder_IsCleared_OnceAWorkFolderTheAdminRemovedIsMadeAgain()
    {
        // Not a drive offline: the folder was deleted, work file and all. The job says how it's cleared.
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        File.Delete(source);
        Directory.Delete(plan.Hidden, true);
        var waiting = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);
        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains($"make an empty folder at {Path.GetDirectoryName(plan.Work)} again", waiting.Reason, StringComparison.Ordinal);
        Assert.Contains("not while a drive is offline", waiting.Reason, StringComparison.Ordinal);

        Directory.CreateDirectory(Path.GetDirectoryName(plan.Work)!);

        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(waiting, TestData.Now).State);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TwoOriginalsThatOnlyLookTheSame_AreBothKept_UntilOneIsTakenAway(bool undoing, bool keepTheOneInPlace)
    {
        // As a power cut can leave a move between two disks: both at full length, one with a stretch that never
        // reached the disk, between the blocks a fingerprint samples.
        const int Size = 3 * 1024 * 1024;
        var source = _library.Film(Size);
        var plan = _library.Plan(source, 400);
        var print = OptimizeFiles.Print(source);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Copy(source, plan.Original!);
        using (var damaged = new FileStream(keepTheOneInPlace ? plan.Original! : source, FileMode.Open, FileAccess.Write))
        {
            damaged.Position = 80_000;
            damaged.WriteByte(0);
        }

        Assert.Equal(print, OptimizeFiles.Print(source));
        Assert.Equal(print, OptimizeFiles.Print(plan.Original!));
        OptimizeFiles.FlushForTests.Value = _ => true;
        var open = OptimizeFilesTests.Record(plan, undoing ? OptimizeState.Done : OptimizeState.Swapping, sourceSize: Size) with { SourcePrint = print, OptimizedPrint = OptimizeFiles.Print(plan.Work), Undoing = undoing };
        var optimized = undoing ? OptimizeFiles.UndoAside(open) : plan.Work;
        File.Move(plan.Work, optimized, true);

        var waiting = Settle(open);

        Assert.Equal((open.State, undoing), (waiting.State, waiting.Undoing));
        Assert.Contains("aren't the same all the way through", waiting.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(plan.Original));
        Assert.True(File.Exists(optimized));
        Assert.Equal(waiting, Settle(waiting));

        // The admin takes the damaged one away, and the next run settles it with the whole one in the library.
        File.Delete(keepTheOneInPlace ? plan.Original! : source);
        TempLibrary.Artwork(source);
        var settled = Settle(waiting);

        Assert.Equal((undoing ? OptimizeState.Undone : OptimizeState.Failed, false), (settled.State, settled.Undoing));
        Assert.False(File.Exists(plan.Original));
        Assert.All(File.ReadAllBytes(source), b => Assert.Equal((byte)'O', b));

        OptimizeRecord Settle(OptimizeRecord record) => undoing ? OptimizeFiles.RecoverUndo(record, TestData.Now) : OptimizeFiles.Recover(record, TestData.Now);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASecondOriginalThatCannotBeRead_KeepsTheJobOpen_WithTheOptimizedFile(bool undoing)
    {
        // Someone with every right (root) can read it all the same.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Copy(source, plan.Original!);
        var open = OptimizeFilesTests.Record(plan, undoing ? OptimizeState.Done : OptimizeState.Swapping) with { SourcePrint = OptimizeFiles.Print(source), OptimizedPrint = OptimizeFiles.Print(plan.Work), Undoing = undoing };
        var optimized = undoing ? OptimizeFiles.UndoAside(open) : plan.Work;
        File.Move(plan.Work, optimized, true);
        OptimizeFiles.FlushForTests.Value = _ => true;
        var mode = File.GetUnixFileMode(plan.Original!);
        File.SetUnixFileMode(plan.Original!, UnixFileMode.None);

        var waiting = Settle(open);

        // Closed here, nothing would say any more that the two differ, or which of them to keep.
        Assert.Equal((open.State, undoing), (waiting.State, waiting.Undoing));
        Assert.Contains("couldn't read to tell", waiting.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(plan.Original));
        Assert.True(File.Exists(optimized));

        File.SetUnixFileMode(plan.Original!, mode);
        var settled = Settle(waiting);

        Assert.Equal((undoing ? OptimizeState.Undone : OptimizeState.Failed, false), (settled.State, settled.Undoing));
        Assert.Equal((byte)'O', TempLibrary.First(source));
        Assert.False(File.Exists(plan.Original));

        OptimizeRecord Settle(OptimizeRecord record) => undoing ? OptimizeFiles.RecoverUndo(record, TestData.Now) : OptimizeFiles.Recover(record, TestData.Now);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASecondOriginalOnADriveThatIsOffline_IsNotTakenForGone(bool undoing)
    {
        // Lumen's folder is on a disk of its own, with the only whole original: the one in the library was cut short
        // by the power going, at its full length.
        const int Size = 3 * 1024 * 1024;
        var source = _library.Film(Size);
        var plan = _library.Plan(source, 400);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
        File.Copy(source, plan.Original!);
        using (var damaged = new FileStream(source, FileMode.Open, FileAccess.Write))
        {
            damaged.Position = 80_000;
            damaged.WriteByte(0);
        }

        OptimizeFiles.FlushForTests.Value = _ => true;
        var open = OptimizeFilesTests.Record(plan, undoing ? OptimizeState.Done : OptimizeState.Swapping, sourceSize: Size) with { SourcePrint = OptimizeFiles.Print(source), Undoing = undoing };
        var away = Path.Combine(_library.Base, "offline");
        Directory.Move(plan.Hidden, away);

        var waiting = Settle(open);

        Assert.Equal((open.State, undoing), (waiting.State, waiting.Undoing));
        Assert.Contains("can't be seen", waiting.Reason, StringComparison.Ordinal);

        Directory.Move(away, plan.Hidden);
        Assert.Contains("aren't the same all the way through", Settle(waiting).Reason, StringComparison.Ordinal);

        // Or the folder was removed on purpose, and is made again.
        Directory.Delete(plan.Hidden, true);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Work)!);
        Assert.Equal(undoing ? OptimizeState.Undone : OptimizeState.Failed, Settle(waiting).State);

        OptimizeRecord Settle(OptimizeRecord record) => undoing ? OptimizeFiles.RecoverUndo(record, TestData.Now) : OptimizeFiles.Recover(record, TestData.Now);
    }

    [Fact]
    public void Undo_DoesNotMakeLumensFolderAgain_WhereAnotherFileMayBeWaitingOnIt()
    {
        var (record, plan) = Optimized();
        var work = Path.GetDirectoryName(plan.Work)!;
        Directory.Delete(work, true);

        Assert.Contains($"folder at {work}", OptimizeFiles.Undo(record).Problem, StringComparison.Ordinal);
        Assert.False(Directory.Exists(work));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));

        Directory.CreateDirectory(work);
        Assert.Null(OptimizeFiles.Undo(record).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void Undo_OfATitleThatIsGone_IsDone_ThoughLumensWorkFolderIsGoneToo()
    {
        // Nothing to set aside, and the only other copy was moved home by this very Undo.
        var (record, plan) = Optimized();
        File.Delete(plan.Final);
        Directory.Delete(Path.GetDirectoryName(plan.Work)!, true);
        TempLibrary.Write(Path.Combine(Path.GetDirectoryName(plan.Source)!, "poster.jpg"), 10);

        var outcome = OptimizeFiles.Undo(record);

        Assert.Equal((null, false), (outcome.Problem, outcome.Open));
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void AnEarlierOriginalAside_IsNoReasonToKeepAJobOpen()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        TempLibrary.Write(plan.Original!, 1000, (byte)'E');
        var open = OptimizeFilesTests.Record(plan, OptimizeState.Swapping) with { SourcePrint = OptimizeFiles.Print(source) };

        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(open, TestData.Now).State);
        Assert.Equal((byte)'E', TempLibrary.First(plan.Original!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recover_WithTheOptimizedFileInPlace_WaitsForAWorkFolderThatCannotBeSeen(bool inLibrary)
    {
        // The work folder is on a disk of its own, offline: what's in place may be a copy the power cut damaged, and
        // the whole one is on that disk.
        const int Size = 3 * 1024 * 1024;
        var source = _library.Film(1000);
        var plan = _library.Plan(source, Size, inLibrary ? null : _library.InFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
        if (inLibrary)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
            File.Move(source, plan.Original!);
        }

        File.Copy(plan.Work, plan.Final);
        using (var damaged = new FileStream(plan.Final, FileMode.Open, FileAccess.Write))
        {
            damaged.Position = 80_000;
            damaged.WriteByte(0);
        }

        // A fingerprint doesn't tell them apart.
        Assert.Equal(OptimizeFiles.Print(plan.Work), OptimizeFiles.Print(plan.Final));
        OptimizeFiles.FlushForTests.Value = _ => true;
        var work = Path.GetDirectoryName(plan.Work)!;
        var away = Path.Combine(_library.Base, "offline");
        Directory.Move(work, away);
        var open = OptimizeFilesTests.Record(plan, OptimizeState.Swapping, optimizedSize: Size) with { OptimizedPrint = OptimizeFiles.Print(plan.Final) };

        var waiting = OptimizeFiles.Recover(open, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains($"folder at {work}", waiting.Reason, StringComparison.Ordinal);

        Directory.Move(away, work);
        var back = OptimizeFiles.Recover(waiting, TestData.Now);
        Assert.Equal(OptimizeState.Swapping, back.State);
        Assert.Contains("isn't the same all the way through", back.Reason, StringComparison.Ordinal);

        // Or the folder was removed on purpose, and is made again: the one in place stands.
        Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        Assert.Equal(OptimizeState.Done, OptimizeFiles.Recover(waiting, TestData.Now).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recover_DoesNotTakeAWorkFileForGone_WhereItMayNotLook(bool optimizedInPlace)
    {
        // Someone with every right (root) can look all the same.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400, _library.InFolder);
        if (optimizedInPlace)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
            File.Copy(plan.Work, plan.Final);
        }
        else
        {
            File.Delete(source);
        }

        OptimizeFiles.FlushForTests.Value = _ => true;
        var folder = Path.GetDirectoryName(plan.Work)!;
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.None);
        OptimizeRecord waiting;
        try
        {
            waiting = OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        // Closed here, its work file would be cleared as a leftover once the folder can be read again.
        Assert.Equal(OptimizeState.Swapping, waiting.State);
        Assert.Contains("isn't allowed to look", waiting.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));

        var readable = OptimizeFiles.Recover(waiting, TestData.Now);
        Assert.Equal(optimizedInPlace ? OptimizeState.Done : OptimizeState.Swapping, readable.State);
        Assert.Equal(!optimizedInPlace, File.Exists(plan.Work));
    }

    [Fact]
    public void AnOriginalThatTurnedUpAgain_IsSparedAWeek_AndNeverLessThanItWasPromised()
    {
        var (record, _) = Optimized();
        var week = TestData.Now + OptimizeFiles.SpareFor;

        var back = OptimizeFiles.Reconcile(record with { OriginalDeletedAt = TestData.Now }, TestData.Now);
        Assert.Equal((true, week), (back.OriginalKept, back.OriginalDueAt));

        var promised = week.AddDays(3);
        Assert.Equal(promised, OptimizeFiles.Reconcile(record with { OriginalDeletedAt = TestData.Now, OriginalDueAt = promised }, TestData.Now).OriginalDueAt);
    }

    [Fact]
    public void Undo_DoesNotMakeATitlesFolder_WhereADriveLooksOffline()
    {
        // A library folder with a drive of its own mounted inside it. Unmounted, the drive leaves an empty folder: a
        // title's folder made in that would be on the wrong disk, and hidden with the original once the drive is back.
        var mount = Path.Combine(_library.Root, "4K");
        var source = Path.Combine(mount, "Heat (1995)", "Heat (1995).mkv");
        TempLibrary.Write(source, 1000, (byte)'O');
        var plan = _library.Plan(source, 400);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var record = OptimizeFilesTests.Record(plan, OptimizeState.Done);
        Directory.Delete(Path.GetDirectoryName(source)!, true);
        var began = false;

        var refused = OptimizeFiles.Undo(record, () => began = true);

        Assert.Contains("is empty", refused.Problem, StringComparison.Ordinal);
        Assert.Contains(plan.Original!, refused.Problem, StringComparison.Ordinal);
        Assert.False(refused.Open);
        Assert.False(began);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.False(Directory.Exists(Path.GetDirectoryName(source)));

        // An Undo that was already begun stays open, to be finished once the drive is back.
        var open = OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now);
        Assert.True(open.Undoing);
        Assert.Contains("is empty", open.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));

        // The drive back (another title on it shows it's there): the folder is made and the original goes home.
        Directory.CreateDirectory(Path.Combine(mount, "Ronin (1998)"));
        Assert.Null(OptimizeFiles.Undo(record).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void Undo_DoesNotPutAnOriginal_IntoAnEmptyFolder_WhereADriveLooksOffline()
    {
        // The same drive, with the film directly in its folder: unmounted, that folder is still there, and empty.
        var mount = Path.Combine(_library.Root, "4K");
        var source = Path.Combine(mount, "Heat (1995).mkv");
        TempLibrary.Write(source, 1000, (byte)'O');
        var plan = _library.Plan(source, 400);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var record = OptimizeFilesTests.Record(plan, OptimizeState.Done);
        File.Delete(plan.Final);
        var began = false;

        var refused = OptimizeFiles.Undo(record, () => began = true);

        Assert.Contains("is empty", refused.Problem, StringComparison.Ordinal);
        Assert.Contains(plan.Original!, refused.Problem, StringComparison.Ordinal);
        Assert.False(refused.Open);
        Assert.False(began);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.False(File.Exists(source));

        // An Undo that was already begun stays open, to be finished once the drive is back.
        var open = OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now);
        Assert.True(open.Undoing);
        Assert.Contains("is empty", open.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));

        // The drive back (another film on it shows it's there): the original goes home.
        TempLibrary.Write(Path.Combine(mount, "Ronin (1998).mkv"), 10);
        Assert.Null(OptimizeFiles.Undo(record).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void AnUndoCutOffWithTheOptimizedFileSetAside_IsFinished_ThoughThatLeftTheFolderEmpty()
    {
        // A film alone in its folder: it's the Undo itself that emptied it, so that's no sign of a drive offline.
        var (record, plan) = Optimized();
        var aside = OptimizeFiles.UndoAside(record);
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.Move(plan.Final, aside);

        var settled = OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now);

        Assert.Equal(OptimizeState.Undone, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(aside));
    }

    [Theory]
    [InlineData("4K", ".mkv")]
    [InlineData("4K films", ".avi")]
    public void ASwapCutOff_OnADriveInsideTheLibrary_WaitsForThatDrive(string name, string extension)
    {
        // The film was all there was directly in the drive's folder: aside, it leaves that as empty as the drive being
        // offline does. What tells them apart is that the folder was a drive when the swap began.
        var (record, plan) = AloneOnADrive(name, extension);
        Aside(plan);

        foreach (var gone in new[] { false, true })
        {
            // Offline: its folder is left empty, or isn't left at all.
            Drives();
            if (gone)
            {
                Directory.Delete(Path.GetDirectoryName(plan.Source)!);
            }

            var open = OptimizeFiles.Recover(record, TestData.Now);

            Assert.Equal(OptimizeState.Swapping, open.State);
            Assert.Contains(gone ? "is gone" : "is empty", open.Reason, StringComparison.Ordinal);
            Assert.Contains(plan.Original!, open.Reason, StringComparison.Ordinal);
            Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
            Assert.False(File.Exists(plan.Source));
        }

        // Back, still with nothing on it: the original goes home.
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Source)!);
        Drives(name);
        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(record, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Theory]
    [InlineData("ext4", 500_000_000_000)]
    [InlineData("ext4", 3_900_000_000_000)]
    [InlineData("overlay", 4_000_000_000_000)]
    public void ASwapCutOff_WaitsForItsDrive_WhereAContainerWasGivenTheHostsEmptyFolderInstead(string format, long size)
    {
        // The container started with the drive offline: something is attached at its folder all the same.
        var (record, plan) = AloneOnADrive();
        Aside(plan);
        var folder = OptimizeFiles.RealPath(Path.GetDirectoryName(plan.Source)!)!;
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive> { [folder] = new(format, size) };

        var open = OptimizeFiles.Recover(record, TestData.Now);

        Assert.Equal(OptimizeState.Swapping, open.State);
        Assert.Contains("put right at the next run once it's back", open.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.False(File.Exists(plan.Source));
    }

    [Theory]
    [InlineData("zfs", 260_000_000_000, 200_000_000_000)]
    [InlineData("nfs4", 260_000_000_000, 200_000_000_000)]
    [InlineData("btrfs", 4_000_000_000_000, 3_999_500_000_000)]
    public void ADriveWhoseSizeMovesWithWhatIsStored_IsStillThatDrive(string format, long before, long after)
    {
        // A film alone on part of a nearly full pool: moved to another part, it takes its own size off the total.
        var (_, plan) = AloneOnADrive();
        var folder = OptimizeFiles.RealPath(Path.GetDirectoryName(plan.Source)!)!;
        OptimizeFiles.DrivesForTests.Value = () => new Dictionary<string, OptimizeDrive> { [folder] = new(format, Directory.EnumerateFileSystemEntries(folder).Any() ? before : after) };
        var drive = OptimizeFiles.Drive(plan.Source);
        Assert.Equal(before, drive!.Size);

        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(plan.Source)!.Value, 400, drive).Placed);
        Assert.Equal((byte)'N', TempLibrary.First(plan.Final));

        Assert.Null(OptimizeFiles.Undo(OptimizeFilesTests.Record(plan, OptimizeState.Done) with { Drive = drive }).Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void ADriveGoingOfflineBetweenASwapsTwoMoves_LeavesTheOriginalAside_AndNothingInItsFolder()
    {
        var (record, plan) = AloneOnADrive();
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            File.Move(from, to);
            Drives();
        };

        var placed = OptimizeFiles.Place(plan, FileStamp.Of(plan.Source)!.Value, 400, Big);

        Assert.True(placed.Stranded);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));
        Assert.False(File.Exists(plan.Final));

        OptimizeFiles.MoveForTests.Value = null;
        Drives("4K");
        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(record, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUndoWhoseDriveAndLumensFolderBothDropOut_StaysOpen(bool asideFromBefore)
    {
        var (record, plan) = AloneOnADrive();
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(plan.Source)!.Value, 400, Big).Placed);
        record = record with { State = OptimizeState.Done, Undoing = asideFromBefore };
        if (asideFromBefore)
        {
            File.Move(plan.Final, OptimizeFiles.UndoAside(record));
        }

        var work = Path.GetDirectoryName(plan.Work)!;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (from == plan.Original)
            {
                Drives();
                Directory.Move(work, work + "-away");
                throw new IOException("Input/output error");
            }

            File.Move(from, to);
        };

        // The optimized file, set aside, can't be seen: the Undo closed now, it would be cleared as a leftover later.
        Assert.True(asideFromBefore ? OptimizeFiles.RecoverUndo(record, TestData.Now).Undoing : OptimizeFiles.Undo(record).Open);
        Assert.True(Directory.Exists(work + "-away"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AResumedUndo_StaysOpen_WhenLumensFolderCantBeLookedIn(bool folderEmpty)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var record = OptimizeFilesTests.Record(plan, OptimizeState.Done) with { Undoing = true };
        File.Move(plan.Final, OptimizeFiles.UndoAside(record));
        if (!folderEmpty)
        {
            TempLibrary.Write(Path.Combine(Path.GetDirectoryName(source)!, "poster.jpg"), 10, (byte)'P');
        }

        var tried = false;
        OptimizeFiles.MoveForTests.Value = (_, _) =>
        {
            tried = true;
            throw new IOException("Input/output error");
        };
        var work = Path.GetDirectoryName(plan.Work)!;
        var mode = File.GetUnixFileMode(work);
        File.SetUnixFileMode(work, UnixFileMode.None);
        try
        {
            record = OptimizeFiles.RecoverUndo(record, TestData.Now);
        }
        finally
        {
            File.SetUnixFileMode(work, mode);
        }

        // Closed here, the optimized file set aside would be cleared as a leftover once the folder can be read again.
        // And the film's folder being empty may be a drive's that's offline: nothing is moved there.
        Assert.True(record.Undoing);
        Assert.Equal(!folderEmpty, tried);
    }

    [Fact]
    public void AResumedUndo_StaysOpen_WhenLumensFolderIsBackOnlyAfterTheFirstLook()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        var record = OptimizeFilesTests.Record(plan, OptimizeState.Done) with { Undoing = true };
        File.Move(plan.Final, OptimizeFiles.UndoAside(record));
        TempLibrary.Write(Path.Combine(Path.GetDirectoryName(source)!, "poster.jpg"), 10, (byte)'P');
        var work = Path.GetDirectoryName(plan.Work)!;
        Directory.Move(work, work + "-away");
        OptimizeFiles.MoveForTests.Value = (_, _) =>
        {
            Directory.Move(work + "-away", work);
            throw new IOException("Input/output error");
        };

        Assert.True(OptimizeFiles.RecoverUndo(record, TestData.Now).Undoing);
        Assert.True(File.Exists(OptimizeFiles.UndoAside(record)));
    }

    [Fact]
    public void ADriveComingBackDuringRecovery_HasItsPartCopyCleared()
    {
        var (record, plan) = AloneOnADrive(extension: ".avi");
        Aside(plan);
        var folder = Path.GetDirectoryName(plan.Source)!;
        var drive = OptimizeFiles.RealPath(folder)!;
        var looked = false;
        OptimizeFiles.DrivesForTests.Value = () =>
        {
            // Back at the moment it's looked for, with the part of the new file that had got there.
            looked = true;
            TempLibrary.Write(plan.Final, 150, (byte)'N');
            return new Dictionary<string, OptimizeDrive> { [drive] = Big };
        };

        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(record, TestData.Now).State);
        Assert.True(looked);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(plan.Final));
    }

    [Fact]
    public void ASwapCutOff_OnWhatWasADrive_IsPutRight_OnceTheFolderHasAFileInIt()
    {
        // The way out the card gives, for a drive that isn't coming back.
        var (record, plan) = AloneOnADrive();
        Aside(plan);
        Drives();
        TempLibrary.Write(Path.Combine(Path.GetDirectoryName(plan.Source)!, "here.txt"), 1);

        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(record, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void ASwapCutOff_WithTheFilmAloneInItsFolder_IsPutRight()
    {
        var source = _library.Film(1000);
        var plan = _library.Plan(source, 400);
        Aside(plan);
        Drives("4K");

        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(OptimizeFilesTests.Record(plan, OptimizeState.Swapping), TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void AnUndoCutOff_OnADriveInsideTheLibrary_WaitsForThatDrive()
    {
        var (record, plan) = AloneOnADrive();
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(plan.Source)!.Value, 400, Big).Placed);
        record = record with { State = OptimizeState.Done, Undoing = true };
        var aside = OptimizeFiles.UndoAside(record);
        File.Move(plan.Final, aside);
        Drives();

        var open = OptimizeFiles.RecoverUndo(record, TestData.Now);

        Assert.True(open.Undoing);
        Assert.Contains("is empty", open.Reason, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(aside));
        Assert.False(File.Exists(plan.Source));

        Drives("4K");
        Assert.Equal(OptimizeState.Undone, OptimizeFiles.RecoverUndo(open, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.False(File.Exists(aside));
    }

    [Fact]
    public void ADriveGoingOfflineDuringASwap_LeavesTheOriginalAside()
    {
        var (record, plan) = AloneOnADrive();
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (++moves == 2)
            {
                Drives();
                throw new IOException("Input/output error");
            }

            File.Move(from, to);
        };

        var placed = OptimizeFiles.Place(plan, FileStamp.Of(plan.Source)!.Value, 400, Big);

        Assert.True(placed.Stranded);
        Assert.Contains("looks offline", placed.Problem, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.False(File.Exists(plan.Source));

        OptimizeFiles.MoveForTests.Value = null;
        Drives("4K");
        Assert.Equal(OptimizeState.Failed, OptimizeFiles.Recover(record, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void ADriveGoingOfflineDuringAnUndo_LeavesBothFilesAside()
    {
        var (record, plan) = AloneOnADrive();
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(plan.Source)!.Value, 400, Big).Placed);
        record = record with { State = OptimizeState.Done };
        var moves = 0;
        OptimizeFiles.MoveForTests.Value = (from, to) =>
        {
            if (++moves == 2)
            {
                Drives();
                throw new IOException("Input/output error");
            }

            File.Move(from, to);
        };

        var outcome = OptimizeFiles.Undo(record);

        Assert.True(outcome.Open);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(OptimizeFiles.UndoAside(record)));
        Assert.False(File.Exists(plan.Final));

        OptimizeFiles.MoveForTests.Value = null;
        Drives("4K");
        Assert.Equal(OptimizeState.Undone, OptimizeFiles.RecoverUndo(record with { Undoing = true }, TestData.Now).State);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
    }

    [Fact]
    public void OnlyAFileDirectlyInADrivesFolder_IsOnADriveOfItsOwn()
    {
        Directory.CreateDirectory(Path.Combine(_library.Root, "4K films", "Heat (1995)"));
        Drives("4K films");

        Assert.Equal(Big, OptimizeFiles.Drive(Path.Combine(_library.Root, "4K films", "Heat (1995).mkv")));
        Assert.Null(OptimizeFiles.Drive(Path.Combine(_library.Root, "4K films", "Heat (1995)", "Heat (1995).mkv")));
        Assert.Null(OptimizeFiles.Drive(Path.Combine(_library.Root, "Heat (1995).mkv")));

        OptimizeFiles.DrivesForTests.Value = () => throw new IOException("no list");
        Assert.Null(OptimizeFiles.Drive(Path.Combine(_library.Root, "4K films", "Heat (1995).mkv")));
    }

    [Theory]
    [InlineData("/media/My 4K", "ext4")]
    [InlineData("/media/two", "nfs4")]
    [InlineData("/media", "zfs tank/media")]
    [InlineData("/media/My", null)]
    [InlineData("/media/4K", null)]
    public void WhatIsAttachedAtAFolder_IsReadFromLinuxsOwnList(string folder, string? format)
    {
        string[] mounts =
        [
            "overlay / overlay rw,relatime 0 0",
            "tank/media /media zfs rw 0 0",
            "/dev/sdb1 /media/My\\0404K ext4 rw,relatime 0 0",
            "systemd-1 /media/two autofs rw 0 0",
            "nas:/two /media/two nfs4 rw 0 0",
        ];

        Assert.Equal(format, OptimizeFiles.MountedAs(mounts, folder));
    }

    [Fact]
    public void AnOfflineZfsDataset_IsntTakenForTheOneAboveIt()
    {
        // A container's volume is the dataset, and while that's offline, its empty folder in the dataset above.
        var drive = Attached("tank/media/4K", 1000);

        Assert.False(drive.Is(Attached("tank/media", 1000)));
        Assert.True(drive.Is(Attached("tank/media/4K", 2000)));

        static OptimizeDrive Attached(string dataset, long size) =>
            new(OptimizeFiles.MountedAs([$"{dataset} /media/4K zfs rw 0 0"], "/media/4K")!, size);
    }

    [Fact]
    public void TheSystemsOwnListOfDrives_CanBeRead()
    {
        // The one drive every system but Windows has, asked of the system itself. On Windows, a network path is no
        // drive, and asking about one isn't an error.
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(OptimizeFiles.Drive(@"\\localhost\films\heat.mkv"));
            return;
        }

        Assert.True(OptimizeFiles.Drive("/heat.mkv")?.Size > 0);
        Assert.Null(OptimizeFiles.Drive(Path.Combine(_library.Root, "heat.mkv")));
    }

    [Fact]
    public void Undo_MakesEveryFolderThatWentWithTheTitle_UnderOneThatIsStillInUse()
    {
        // A show deleted, season folder and all: the library folder itself is there, with Lumen's own folder in it.
        var source = Path.Combine(_library.Root, "The Wire", "Season 1", "S01E01.mkv");
        TempLibrary.Write(source, 1000, (byte)'O');
        var plan = _library.Plan(source, 400);
        Assert.True(OptimizeFiles.Place(plan, FileStamp.Of(source)!.Value, 400).Placed);
        Directory.Delete(Path.Combine(_library.Root, "The Wire"), true);

        Assert.Null(OptimizeFiles.Undo(OptimizeFilesTests.Record(plan, OptimizeState.Done)).Problem);

        Assert.Equal((byte)'O', TempLibrary.First(source));
    }

    [Fact]
    public void Undo_PutsTheOriginalBack_WhenItsTitlesFolderWentWithTheOptimizedFile()
    {
        // The title deleted in Jellyfin, or its folder renamed by an upgrade: the kept original is all that's left.
        var (record, plan) = Optimized();
        Directory.Delete(Path.GetDirectoryName(plan.Final)!, true);

        var outcome = OptimizeFiles.Undo(record);

        Assert.Null(outcome.Problem);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Source));
        Assert.Equal(1000, new FileInfo(plan.Source).Length);
        Assert.False(File.Exists(plan.Original));
    }

    [Fact]
    public void DeleteOriginal_OfAFileNoLongerWhereLumenPutIt_KeepsIt_AndSaysUndoIsTheWayOn()
    {
        var (record, plan) = Optimized();
        File.Delete(plan.Final);

        var gone = OptimizeFiles.DeleteOriginal(record);

        Assert.Contains(plan.Final, gone, StringComparison.Ordinal);
        Assert.Contains("Undo puts the original back", gone, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));

        // Another file there is not that: Undo wouldn't put the original back over it.
        TempLibrary.Write(plan.Final, 300, (byte)'X');
        var changed = OptimizeFiles.DeleteOriginal(record);

        Assert.DoesNotContain("Undo", changed, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(plan.Original!));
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
        TempLibrary.Artwork(plan.Final);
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
    public void Sweep_KeepsAnOpenJobsWorkFile_WhenItsFolderIsReachedByAnotherPath()
    {
        // One folder under two names: a library folder added twice, or the folder for optimized files now set
        // through a link. The job's record names the file by the path it was made under.
        var hidden = Path.Combine(_library.Root, ".lumen");
        var open = Path.Combine(hidden, "work", "0123456789abcdef0123456789abcdef.mkv");
        var aside = Path.Combine(hidden, "work", "undo-00112233445566778899aabbccddeeff.mkv");
        TempLibrary.Write(open, 400);
        TempLibrary.Write(aside, 400);
        TempLibrary.Write(Path.Combine(hidden, "work", "fedcba9876543210fedcba9876543210.mkv"), 300);
        var recorded = new HashSet<string>
        {
            Path.Combine(_library.Base, "another-name", ".lumen", "work", Path.GetFileName(open)),
            Path.Combine(_library.Base, "another-name", ".lumen", "work", Path.GetFileName(aside)),
        };

        Assert.Equal(1, OptimizeFiles.Sweep(hidden, recorded));

        Assert.Equal(new[] { open, aside }.Order(), Directory.EnumerateFiles(Path.Combine(hidden, "work")).Order());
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

    /// <summary>A film that is all there is directly in the folder of a drive inside the library, with the swap of it
    /// on record as begun.</summary>
    private (OptimizeRecord Record, OptimizePlan Plan) AloneOnADrive(string name = "4K", string extension = ".mkv")
    {
        var source = Path.Combine(_library.Root, name, "Heat (1995)" + extension);
        TempLibrary.Write(source, 1000, (byte)'O');
        Drives(name);
        Assert.Equal(Big, OptimizeFiles.Drive(source));
        var plan = _library.Plan(source, 400);
        return (OptimizeFilesTests.Record(plan, OptimizeState.Swapping) with { Drive = Big }, plan);
    }

    /// <summary>The folders in the library that are drives of their own from now on, and no others.</summary>
    private void Drives(params string[] names)
    {
        var drives = names.ToDictionary(n => OptimizeFiles.RealPath(Path.Combine(_library.Root, n))!, _ => Big);
        OptimizeFiles.DrivesForTests.Value = () => drives;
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
