using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>
/// One file through the whole pipeline, with FFmpeg faked and made-up files in a temp folder. Each test ends by looking
/// at the disk: what matters is where the original's bytes are.
/// </summary>
public sealed class OptimizeRunnerTests : IDisposable
{
    private readonly OptimizeHarness _h = new();
    private readonly List<double> _progress = [];

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task ASmallerVerifiedFile_ReplacesTheOriginal_WhichIsKept()
    {
        var film = _h.Film();

        var outcome = await Run(film);

        var record = outcome.Record!;
        Assert.Equal(OptimizeState.Done, record.State);
        Assert.Equal((1000, 400), (record.SourceSize, record.OptimizedSize));
        Assert.Equal(600, record.Saved);
        Assert.True(record.OriginalKept);
        Assert.Equal((byte)'N', TempLibrary.First(film.Path!));
        Assert.Equal((byte)'O', TempLibrary.First(record.Original!));
        Assert.False(File.Exists(record.Work));
        Assert.True(File.Exists(Path.Combine(_h.Library.Root, ".lumen", ".ignore")));

        // On record as a swap in progress before a file moved, then as done.
        Assert.Equal([OptimizeState.Swapping, OptimizeState.Done], _h.Journal.Saves.Select(s => s.State));
        Assert.Equal([film.Path!], _h.Host.Changed);
        Assert.Equal(100, _progress[^1]);
    }

    [Fact]
    public async Task ALargerFile_IsDiscarded_TheOriginalStays_AndNoSavingIsReported()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 1400;

        var outcome = await Run(film);

        // Stopped as soon as it had outgrown the original: it's never probed or decoded.
        AssertNoSaving(outcome, film, "larger");
        Assert.DoesNotContain(_h.Tools.Calls, c => c.Contains("-max_interleave_delta"));
    }

    [Fact]
    public async Task AFileThatIsLargerOnlyOnceItIsWhole_IsDiscardedAtTheFinalMeasure()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 900;

        // Under the original's size all through the encode, over it by the time it's measured.
        _h.Tools.DuringDecode = () => TempLibrary.Write(_h.Tools.Calls.Single(c => c.Contains("-c:v:0"))[^1], 1400, (byte)'N');

        var outcome = await Run(film);

        AssertNoSaving(outcome, film, "larger");
        Assert.Equal(1400, outcome.Record!.OptimizedSize);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(900)]
    public async Task ANewFileThatIsNoLongerTheOneThatWasChecked_IsNotSwappedIn(int changedTo)
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 900;

        // Smaller than the original either way, so only its being another file than the one checked stops it.
        _h.Tools.DuringDecode = () => TempLibrary.Write(_h.Tools.Calls.Single(c => c.Contains("-c:v:0"))[^1], changedTo, (byte)'X');

        var outcome = await Run(film);

        AssertFailed(outcome, film, "changed after it was checked");
        Assert.True(outcome.Record!.Retry);
    }

    [Fact]
    public async Task AnOriginalSwappedForAnotherOfTheSameSizeAndDateDuringTheEncode_IsLeftAlone()
    {
        // What a sync or an import that keeps dates does: the size and the date say nothing has changed.
        var film = _h.Film();
        var dated = File.GetLastWriteTimeUtc(film.Path!);
        _h.Tools.DuringEncode = () =>
        {
            TempLibrary.Write(film.Path!, 1000, (byte)'Z');
            File.SetLastWriteTimeUtc(film.Path!, dated);
        };

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains("changed while it was being optimized", outcome.Record.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(_h.Journal.Saves, s => s.State is OptimizeState.Swapping or OptimizeState.Done);
        Assert.Equal((byte)'Z', TempLibrary.First(film.Path!));
        Assert.Equal(dated, File.GetLastWriteTimeUtc(film.Path!));
        Assert.False(Directory.Exists(Path.Combine(_h.Library.Root, ".lumen", "originals")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_h.Library.Root, ".lumen", "work")));
    }

    [Fact]
    public async Task AnEqualFile_IsDiscarded_TheOriginalStays_AndNoSavingIsReported()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 1000;

        var outcome = await Run(film);

        AssertNoSaving(outcome, film, null);
    }

    [Fact]
    public async Task AnEmptyNewFile_IsAnUnknownSize_TheOriginalStays_AndNoSavingIsReported()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 0;

        var outcome = await Run(film);

        AssertNoSaving(outcome, film, "couldn't be read");
    }

    [Fact]
    public async Task ANewFileThatVanishesBeforeItIsMeasured_IsAnUnknownSize_AndTheOriginalStays()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => null;

        var outcome = await Run(film);

        AssertNoSaving(outcome, film, "couldn't be read");
    }

    [Fact]
    public async Task AFileThatFailsVerification_IsDiscarded_EvenThoughItIsSmaller()
    {
        var film = _h.Film();
        _h.Tools.OutputJson = FakeTools.Json("hevc", seconds: 60, marked: true);

        var outcome = await Run(film);

        AssertFailed(outcome, film, "didn't pass its checks");
    }

    [Fact]
    public async Task AFileWithDecodeErrors_IsDiscarded()
    {
        var film = _h.Film();
        _h.Tools.DecodeErrors = 3;

        AssertFailed(await Run(film), film, "3 errors");
    }

    [Fact]
    public async Task AFileWhoseDecodeDoesNotFinish_IsDiscarded()
    {
        var film = _h.Film();
        _h.Tools.DecodeCompletes = false;

        AssertFailed(await Run(film), film, "couldn't be decoded");
    }

    [Fact]
    public async Task AFileFfprobeCannotRead_IsDiscarded()
    {
        var film = _h.Film();
        _h.Tools.OutputJson = null;

        AssertFailed(await Run(film), film, "couldn't read the new file");
    }

    [Fact]
    public async Task AFileThatLostAnAudioTrack_IsDiscarded()
    {
        var film = _h.Film();
        _h.Tools.OutputJson = FakeTools.Json("hevc", marked: true, audio: "opus");

        AssertFailed(await Run(film), film, "audio");
    }

    [Fact]
    public async Task AFailedEncode_LeavesTheOriginal_AndSaysWhatFfmpegSaid()
    {
        var film = _h.Film();
        _h.Tools.EncoderWorks = _ => false;

        var outcome = await Run(film);

        AssertFailed(outcome, film, "Error while opening encoder");
        Assert.Equal(["libx265"], _h.Tools.Encodes);
    }

    [Fact]
    public async Task WhenTheGraphicsCardFailsOnAFile_AutomaticTriesTheProcessor()
    {
        var film = _h.Film();
        _h.Tools.EncoderWorks = encoder => encoder == "libx265";
        var choice = new EncoderChoice(new OptimizeEncoder("hevc_nvenc"), new OptimizeEncoder("libx265"), null);

        var outcome = await Run(film, choice: choice);

        Assert.Equal(OptimizeState.Done, outcome.Record!.State);
        Assert.Equal("libx265", outcome.Record.Encoder);
        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
    }

    // As with cover art among its streams. The film has 2,880 frames: 120 s at 24 a second, or as many as it says itself,
    // which counts for more than a rate that says otherwise.
    [Theory]
    [InlineData("\"avg_frame_rate\":\"24/1\"")]
    [InlineData("\"avg_frame_rate\":\"25/1\",\"nb_frames\":\"2880\"")]
    public async Task AFileFfmpegGivesNoPositionFor_IsFollowedByItsFrames(string video)
    {
        var film = _h.Film();
        _h.Tools.SourceJson = FakeTools.Json("h264").Replace("\"avg_frame_rate\":\"0/0\"", video, StringComparison.Ordinal);
        _h.Tools.Reports = ["frame=720", "out_time=N/A", "progress=continue", "frame=1440", "out_time=N/A", "progress=continue"];

        await Run(film);

        Assert.Equal([OptimizeActivity.EncodeShare / 4, OptimizeActivity.EncodeShare / 2, OptimizeActivity.EncodeShare], _progress.Where(p => p > 0).Take(3));
    }

    [Fact]
    public async Task StoppingMidEncode_LeavesTheOriginalAlone_AndNotesTheFileToComeBackTo()
    {
        var film = _h.Film();
        using var cancel = new CancellationTokenSource();
        _h.Tools.DuringEncode = cancel.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(film, token: cancel.Token));

        // Not a failure of the file: it's tried again, after the files no run has got to yet.
        var note = Assert.Single(_h.Journal.Saves);
        Assert.Equal((OptimizeState.Failed, true), (note.State, note.Retry));
        Assert.Equal(OptimizeSkip.None, _h.Journal.History("hevc")(film));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task WhenTheJournalCannotBeWritten_NothingIsMoved_AndTheRunStops()
    {
        var film = _h.Film();
        _h.Journal.Fails = _ => true;

        await Assert.ThrowsAsync<OptimizeStopException>(() => Run(film));

        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task WhenTheJournalRefusesTheWrite_NothingIsMoved_AndTheRunStopsTheSameWay()
    {
        // A history file or folder Jellyfin may not write to, where the test above has a full disk.
        var film = _h.Film();
        _h.Journal.Fails = _ => true;
        _h.Journal.Refused = true;

        await Assert.ThrowsAsync<OptimizeStopException>(() => Run(film));

        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AStop_IsStillAStop_WhenTheJournalRefusesTheNoteOfIt()
    {
        var film = _h.Film();
        using var cancel = new CancellationTokenSource();
        _h.Tools.DuringEncode = cancel.Cancel;
        _h.Journal.Fails = _ => true;
        _h.Journal.Refused = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(film, token: cancel.Token));

        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task WhenTheLastJournalWriteFails_TheSwapIsStillOnRecord_AndRecoveryFinishesIt()
    {
        var film = _h.Film();
        _h.Journal.Fails = record => record.State == OptimizeState.Done;

        await Assert.ThrowsAsync<OptimizeStopException>(() => Run(film));

        var swapping = Assert.Single(_h.Journal.All());
        Assert.Equal(OptimizeState.Swapping, swapping.State);
        var settled = OptimizeFiles.Recover(swapping, TestData.Now);
        Assert.Equal(OptimizeState.Done, settled.State);
        Assert.Equal((byte)'O', TempLibrary.First(settled.Original!));
        Assert.Equal((byte)'N', TempLibrary.First(settled.Final));
    }

    [Fact]
    public async Task AFileThatChangedSinceTheScan_IsLeftForNextTime()
    {
        var film = _h.Film();
        TempLibrary.Write(film.Path!, 2000, (byte)'X');

        var outcome = await Run(film);

        Assert.Null(outcome.Record);
        Assert.NotNull(outcome.PassedOver);
        Assert.Empty(_h.Tools.Calls);
        Assert.Empty(_h.Journal.Saves);
        Assert.Equal((byte)'X', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task AFileOutsideEveryLibraryFolder_IsLeftAlone()
    {
        var film = _h.Film();
        _h.Host.Folders.Clear();

        var outcome = await Run(film);

        Assert.Null(outcome.Record);
        Assert.Empty(_h.Tools.Calls);
    }

    [Theory]
    [InlineData(1L << 30, 512L << 20)] // A small disk: 5% of it would be next to nothing.
    [InlineData(200L << 30, 10L << 30)]
    [InlineData(8L << 40, 50L << 30)] // A big one: 5% of it would be hundreds of gigabytes.
    public async Task ADiskIsNeverFilledPastItsReserve_WhateverItsSize(long total, long reserve)
    {
        var film = _h.Film();
        string? asked = null;
        _h.Runner.DiskSpace = folder =>
        {
            asked = folder;
            return (1000 + reserve - 1, total);
        };

        var outcome = await Run(film);

        // Passed over before any tool reads it, and asked of a folder that's there: Lumen's own isn't made yet.
        Assert.Null(outcome.Record);
        Assert.True(outcome.NoRoom);
        Assert.Contains("free space", outcome.PassedOver, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Calls);
        Assert.Equal(_h.Library.Root, asked);
        AssertOriginalInPlace(film);

        // One byte more, and there's room for the new file with the reserve left over.
        _h.Runner.DiskSpace = _ => (1000 + reserve, total);
        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);
    }

    [Fact]
    public async Task OnAFullDisk_WhatMoreRoomWouldNotSettle_IsStillWhatsSaid()
    {
        var film = _h.Film();
        _h.Runner.DiskSpace = _ => (0, 1L << 40);
        var elsewhere = Directory.CreateDirectory(Path.Combine(_h.Library.Base, "elsewhere")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(_h.Library.Root, ".lumen"), elsewhere);

        var outcome = await Run(film);

        Assert.False(outcome.NoRoom);
        Assert.Contains("is a link", outcome.PassedOver, StringComparison.Ordinal);
        Assert.Empty(_h.Tools.Calls);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task ADiskThatDoesNotSayHowBigItIs_HoldsNothingUp()
    {
        var film = _h.Film();
        _h.Runner.DiskSpace = _ => null;

        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);
    }

    [Fact]
    public void TheRealDisksRoom_IsReadFromAnyFolderOnIt()
    {
        var runner = new OptimizeRunner(_h.Host, _h.Tools, _h.Journal, _h.Time, new ListLogger<OptimizeRunner>());

        var disk = runner.DiskSpace(_h.Library.Root);

        Assert.True(disk is { Free: > 0 } && disk.Value.Total >= disk.Value.Free);
    }

    [Theory]
    [InlineData("hevc", false)]
    [InlineData("av1", false)]
    [InlineData("h264", true)]
    public async Task AFileThatTurnsOutToBeOptimizedAlready_IsNotEncoded(string codec, bool marked)
    {
        var film = _h.Film();
        _h.Tools.SourceJson = FakeTools.Json(codec, marked: marked);

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.NoSaving, outcome.Record!.State);
        Assert.Empty(_h.Tools.Encodes);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AnUnreadableOriginal_FailsWithoutAnEncode()
    {
        var film = _h.Film();
        _h.Tools.SourceJson = null;

        var outcome = await Run(film);

        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Empty(_h.Tools.Encodes);
    }

    [Fact]
    public async Task IntoAnotherFolder_TheLibraryIsUntouched()
    {
        var film = _h.Film();

        var outcome = await Run(film, _h.Library.InFolder);

        var record = outcome.Record!;
        Assert.Equal(OptimizeState.Done, record.State);
        Assert.Null(record.Original);
        Assert.False(record.OriginalKept);
        Assert.Equal((byte)'N', TempLibrary.First(record.Final));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.False(Directory.Exists(Path.Combine(_h.Library.Root, ".lumen")));
    }

    [Fact]
    public async Task IntoAnotherFolder_ALargerFileIsNotKeptEither()
    {
        var film = _h.Film();
        _h.Tools.WorkSize = _ => 1400;

        var outcome = await Run(film, _h.Library.InFolder);

        Assert.Equal(OptimizeState.NoSaving, outcome.Record!.State);
        Assert.False(File.Exists(outcome.Record.Final));
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public async Task WithoutFfmpeg_TheRunStops()
    {
        var film = _h.Film();
        _h.Host.FfmpegPath = null;

        await Assert.ThrowsAsync<OptimizeStopException>(() => Run(film));
    }

    [Fact]
    public async Task TheEncode_IsGivenTheFilesPathsAsSingleArguments()
    {
        var film = _h.Film("It's a \"Mad\"; World $(1963)");

        await Run(film);

        var encode = _h.Tools.Calls.Single(c => c.Contains("-c:v:0"));
        Assert.Contains(film.Path!, encode);
        Assert.Equal(film.Path!, encode[encode.ToList().IndexOf("-i") + 1]);
    }

    private Task<FileOutcome> Run(StorageFile film, OptimizeSettings? settings = null, EncoderChoice? choice = null, CancellationToken token = default) =>
        _h.Runner.RunAsync(film, settings ?? TempLibrary.InLibrary, choice ?? OptimizeHarness.Software, _progress.Add, token);

    private void AssertOriginalInPlace(StorageFile film)
    {
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
        Assert.Equal(1000, new FileInfo(film.Path!).Length);
        var hidden = Path.Combine(_h.Library.Root, ".lumen");
        Assert.False(Directory.Exists(Path.Combine(hidden, "originals")));
        Assert.True(!Directory.Exists(Path.Combine(hidden, "work")) || !Directory.EnumerateFiles(Path.Combine(hidden, "work")).Any());
        Assert.Empty(_h.Host.Changed);
    }

    private void AssertNoSaving(FileOutcome outcome, StorageFile film, string? reason)
    {
        Assert.Equal(OptimizeState.NoSaving, outcome.Record!.State);
        Assert.Equal(0, outcome.Record.Saved);
        Assert.False(outcome.Record.OriginalKept);
        if (reason is not null)
        {
            Assert.Contains(reason, outcome.Record.Reason, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(_h.Journal.Saves, s => s.State is OptimizeState.Swapping or OptimizeState.Done);
        AssertOriginalInPlace(film);
    }

    private void AssertFailed(FileOutcome outcome, StorageFile film, string reason)
    {
        Assert.Equal(OptimizeState.Failed, outcome.Record!.State);
        Assert.Contains(reason, outcome.Record.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_h.Journal.Saves, s => s.State is OptimizeState.Swapping or OptimizeState.Done);
        AssertOriginalInPlace(film);
    }
}
