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

    private static EncoderChoice WithFallback => new(new OptimizeEncoder("hevc_nvenc"), new OptimizeEncoder("libx265"), null);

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

        var outcome = await Run(film, TempLibrary.InLibrary with { Quality = OptimizeSettings.Highest }, choice);

        Assert.Equal(OptimizeState.Done, outcome.Record!.State);
        Assert.Equal("libx265", outcome.Record.Encoder);
        Assert.Equal(["hevc_nvenc", "libx265"], _h.Tools.Encodes);
        Assert.Contains("-cq 16 ", _h.Tools.EncodeArguments[0], StringComparison.Ordinal);
        Assert.Contains("-crf 20 ", _h.Tools.EncodeArguments[1], StringComparison.Ordinal);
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
        Assert.Equal(OptimizeSkip.None, _h.Journal.History("hevc", OptimizeSettings.Standard)(film));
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
    public async Task ADiskThatAnswersZeroForItsSize_HoldsNothingUp()
    {
        // As some network and FUSE mounts do: that's "I don't know", not "full".
        var film = _h.Film();
        _h.Runner.DiskSpace = _ => (0, 0);

        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // It doesn't say how big it is, so only FFmpeg can tell.
    public async Task ADiskThatFillsUpDuringTheEncode_HasTheFileTriedAgain_AndIsNamedAsTheReason(bool saysItsSize)
    {
        var film = _h.Film();
        _h.Runner.DiskSpace = _ => saysItsSize ? (1L << 40, 1L << 41) : (0, 0);
        _h.Tools.EncodeExit = 1;
        _h.Tools.EncodeErrors = "[out#0/matroska] Error muxing a packet: No space left on device\nConversion failed!";

        var outcome = await Run(film, choice: WithFallback);

        AssertFailed(outcome, film, "disk filled up");
        Assert.True(outcome.Record!.Retry);

        // The other encoder would have had no more room.
        Assert.Single(_h.Tools.Encodes);
    }

    [Fact]
    public async Task ADiskThatIsShortByTheTimeFfmpegFails_HasTheFileTriedAgain_WithFfmpegsOwnReason()
    {
        var film = _h.Film();
        long free = 1L << 40;
        _h.Runner.DiskSpace = _ => (free, 1L << 41);
        _h.Tools.EncodeExit = 1;
        _h.Tools.DuringEncode = () => free = 0;

        var outcome = await Run(film);

        AssertFailed(outcome, film, _h.Tools.EncodeErrors);
        Assert.Contains("short of free space", outcome.Record!.Reason, StringComparison.Ordinal);
        Assert.True(outcome.Record.Retry);
    }

    [Fact]
    public async Task AFailedCheck_IsStillTheReason_OnADiskThatIsShortByThen()
    {
        var film = _h.Film();
        long free = 1L << 40;
        _h.Runner.DiskSpace = _ => (free, 1L << 41);
        _h.Tools.DecodeErrors = 3;
        _h.Tools.DuringDecode = () => free = 0;

        var outcome = await Run(film);

        AssertFailed(outcome, film, "didn't pass its checks");
        Assert.False(outcome.Record!.Retry);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkFolderThatCannotBeWritten_IsSaidSo_AndTheFileTriedAgain(bool fromTheStart)
    {
        // Someone with every right (root) can write there all the same.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var film = _h.Film();
        var work = Path.Combine(_h.Library.Root, OptimizePaths.HiddenFolder, "work");
        Directory.CreateDirectory(work);
        _h.Tools.WorkSize = _ => null;
        _h.Tools.EncodeExit = 1;
        void Close()
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        FileOutcome outcome;
        if (fromTheStart)
        {
            Close();
        }

        _h.Tools.DuringEncode = Close;
        try
        {
            outcome = await Run(film);
        }
        finally
        {
            File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Contains($"can't write to {work}", outcome.Unwritable, StringComparison.Ordinal);
        if (fromTheStart)
        {
            // Nothing was learned of the file, and no hours were spent on it.
            Assert.Empty(_h.Tools.Encodes);
            Assert.Null(outcome.Record);
            Assert.Empty(_h.Journal.Saves);
        }
        else
        {
            var saved = Assert.Single(_h.Journal.Saves);
            Assert.Equal((OptimizeState.Failed, true), (saved.State, saved.Retry));
        }

        AssertOriginalInPlace(film);
    }

    [Fact]
    public void ALeftoverWorkFile_DoesNotReadAsAFolderThatCannotBeWritten()
    {
        // One a virus scanner still has open can't be taken away, and the folder takes files all the same.
        var plan = _h.Library.Plan(_h.Library.Film(), 400);

        Assert.Null(OptimizeFiles.WorkProblem(plan));

        Assert.Equal(plan.Work, Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(plan.Work)!)));
        Assert.Equal((byte)'N', TempLibrary.First(plan.Work));
    }

    [Fact]
    public async Task AnEncoderThatNoLongerWorks_StopsTheRun_ThoughTheOneBeforeItHung()
    {
        // The first try has the file tried again whatever comes after it; that's no reason not to look.
        var film = _h.Film();
        _h.Tools.EncoderHangs = encoder => encoder != "libx265";
        _h.Tools.EncoderWorks = _ => false;
        _h.Tools.X265TestPasses = false;
        _h.Tools.HardwareTestPasses = false;

        var stop = await Assert.ThrowsAsync<OptimizeStopException>(() => Run(film, choice: WithFallback));

        Assert.Contains("libx265", stop.Message, StringComparison.Ordinal);
        Assert.True(Assert.Single(_h.Journal.Saves).Retry);
    }

    [Fact]
    public async Task AProcessorThatNoLongerEncodes_DoesNotStopTheRun_WhileTheGraphicsCardDoes()
    {
        // The card's file lost its captions, and the processor can't make one either. The next file may have none.
        var film = _h.Film();
        _h.Tools.SourceCaptions = true;
        _h.Tools.KeepsCaptions = encoder => encoder == "libx265";
        _h.Tools.EncoderWorks = encoder => encoder != "libx265";
        _h.Tools.X265TestPasses = false;

        var outcome = await Run(film, choice: WithFallback);

        // Nothing it says of the file, so it's tried again once the processor may be back.
        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Null(outcome.Unwritable);
        AssertOriginalInPlace(film);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedEncode_StopsTheRun_OnlyWhenTheEncoderNoLongerWorksOnAnythingEither(bool broken)
    {
        // The driver updated under a running server, say: every file after this one would fail for good.
        var film = _h.Film();
        _h.Tools.EncoderWorks = _ => false;
        _h.Tools.HardwareTestPasses = !broken;
        var choice = new EncoderChoice(new OptimizeEncoder("hevc_nvenc"), null, null);

        if (broken)
        {
            var stop = await Assert.ThrowsAsync<OptimizeStopException>(() => Run(film, choice: choice));
            Assert.Contains("hevc_nvenc", stop.Message, StringComparison.Ordinal);
            Assert.Contains("stopped working", stop.Message, StringComparison.Ordinal);
        }
        else
        {
            await Run(film, choice: choice);
        }

        var saved = Assert.Single(_h.Journal.Saves);
        Assert.Equal((OptimizeState.Failed, broken), (saved.State, saved.Retry));
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task AFileThatFailsACheck_IsNoReasonToTestTheEncoder()
    {
        var film = _h.Film();
        _h.Tools.DecodeErrors = 3;
        _h.Tools.X265TestPasses = false;

        var outcome = await Run(film);

        Assert.Equal((OptimizeState.Failed, false), (outcome.Record!.State, outcome.Record.Retry));
        Assert.DoesNotContain(_h.Tools.Calls, c => c.Contains("lavfi"));
    }

    [Fact]
    public async Task AnEncoderThatLosesTheClosedCaptions_IsFollowedByOneThatKeepsThem()
    {
        var film = _h.Film();
        _h.Tools.SourceCaptions = true;
        _h.Tools.KeepsCaptions = encoder => encoder == "libx265";
        var choice = new EncoderChoice(new OptimizeEncoder("hevc_videotoolbox"), new OptimizeEncoder("libx265"), null);

        var outcome = await Run(film, choice: choice);

        Assert.Equal((OptimizeState.Done, "libx265"), (outcome.Record!.State, outcome.Record.Encoder));
        Assert.Equal(["hevc_videotoolbox", "libx265"], _h.Tools.Encodes);

        // The original is looked at once, whatever the number of encoders.
        Assert.Single(_h.Tools.Calls, c => c.Contains("-read_intervals") && c[^1] == film.Path);
    }

    [Fact]
    public async Task ClosedCaptions_AreLookedForAtTheSameMomentsOfBothFiles_WhateverLengthEachSays()
    {
        var film = _h.Film();
        _h.Tools.SourceCaptions = true;
        _h.Tools.OutputJson = FakeTools.Json("hevc", seconds: 120.4, marked: true);

        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);

        var looks = _h.Tools.Calls.Where(c => c.Contains("-read_intervals")).Select(c => c[c.ToList().IndexOf("-read_intervals") + 1]).ToList();
        Assert.Equal(2, looks.Count);
        Assert.Equal("12%14,36%38,60%62,84%86,108%110", looks[0]);
        Assert.Equal(looks[0], looks[1]);
    }

    [Fact]
    public async Task ClosedCaptionsMissingFromTheStretches_AreOnlyCalledLost_OnceTheWholeNewFileWasRead()
    {
        var film = _h.Film();
        _h.Tools.SourceCaptions = true;
        _h.Tools.DuringEncode = () => _h.Tools.CaptionsOutsideStretches = true;

        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStretchWithNoPicture_HasTheWholeOriginalRead(bool captions)
    {
        // As in a recording whose sound runs on after its video: what the other stretches show isn't all there is.
        var film = _h.Film();
        _h.Tools.SourceCaptions = captions;
        _h.Tools.CaptionsOutsideStretches = true;
        _h.Tools.EmptyStretches.Add(4);
        _h.Tools.KeepsCaptions = _ => false;

        var outcome = await Run(film);

        Assert.Equal(captions ? OptimizeState.Failed : OptimizeState.Done, outcome.Record!.State);
        Assert.Equal(2, _h.Tools.Calls.Count(c => c.Contains("-show_frames") && c[^1] == film.Path));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)] // Matroska often gives a length for the file only, not for its video.
    [InlineData(false, true)]
    public async Task AWholeFileReadThatBreaksOff_IsNotTakenForAFileWithoutClosedCaptions(bool original, bool ownLength)
    {
        // ffprobe ends as if all was well: a share that dropped out part-way, say.
        var film = _h.Film();
        _h.Tools.SourceCaptions = true;
        if (!ownLength)
        {
            _h.Tools.SourceJson = _h.Tools.SourceJson!.Replace("\"duration\":\"120\",", string.Empty, StringComparison.Ordinal);
            Assert.Null(OptimizeProbe.Parse(_h.Tools.SourceJson)!.VideoSeconds);
        }

        if (original)
        {
            _h.Tools.CaptionsOutsideStretches = true;
            _h.Tools.EmptyStretches.Add(4);
            _h.Tools.WholeLookEndsAt = 40;
        }
        else
        {
            _h.Tools.DuringEncode = () => (_h.Tools.CaptionsOutsideStretches, _h.Tools.WholeLookEndsAt) = (true, 40);
        }

        var outcome = await Run(film);

        AssertFailed(outcome, film, "couldn't look for closed captions");
        Assert.True(outcome.Record!.Retry);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningTheOptimizerOff_EndsALookForClosedCaptions(bool original)
    {
        var film = _h.Film();
        var on = true;
        _h.Tools.SourceCaptions = true;
        _h.Tools.CaptionsOutsideStretches = original;
        _h.Tools.EmptyStretches.Add(4);
        _h.Tools.KeepsCaptions = _ => false;
        _h.Tools.DuringCaptionLook = ofOriginal =>
        {
            if (ofOriginal == original)
            {
                on = false;
                _h.Time.Advance(TimeSpan.FromSeconds(2));
            }
        };

        var outcome = await _h.Runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, _ => { }, () => on, CancellationToken.None);

        // Not a word on the file; the read is stopped part-way, and there's no second, whole one.
        Assert.Equal(original ? 1 : 2, _h.Tools.LooksStopped);
        Assert.Null(outcome.Record);
        Assert.Contains("turned off", outcome.PassedOver, StringComparison.Ordinal);
        Assert.True(Assert.Single(_h.Journal.Saves).Retry);
        Assert.Single(_h.Tools.Calls, c => c.Contains("-show_frames") && (c[^1] == film.Path) == original);
        Assert.Equal(original ? 0 : 1, _h.Tools.Encodes.Count);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public async Task TurningTheOptimizerOff_AtTheEndOfALookForClosedCaptions_LeavesNoLastingFailure()
    {
        // The new file kept none, but by settings that no longer hold: the next ones may keep them.
        var film = _h.Film();
        var on = true;
        _h.Tools.SourceCaptions = true;
        _h.Tools.KeepsCaptions = _ => false;

        // Two pictures for each of the five stretches, and then the whole file, too short a read for the check on the way.
        var pictures = 0;
        _h.Tools.DuringCaptionLook = ofOriginal => on &= ofOriginal || ++pictures <= 10;

        var outcome = await _h.Runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, _ => { }, () => on, CancellationToken.None);

        Assert.Null(outcome.Record);
        Assert.True(Assert.Single(_h.Journal.Saves).Retry);
        AssertOriginalInPlace(film);
    }

    [Fact]
    public void TheMomentsLookedAt_AreCountedFromWhereEachFileStarts()
    {
        // A recording's clock seldom starts at 0, and a new file's always does.
        var recording = OptimizeProbe.Parse(FakeTools.Json("h264"))! with { StartSeconds = 1.4 };

        Assert.Equal([(13.4, 15.4), (37.4, 39.4), (61.4, 63.4), (85.4, 87.4), (109.4, 111.4)], OptimizeCommand.CaptionStretches(recording, recording.StartSeconds));
        Assert.Equal([(12, 14), (36, 38), (60, 62), (84, 86), (108, 110)], OptimizeCommand.CaptionStretches(recording, 0));
    }

    [Fact]
    public async Task AWorkFileThatCannotBeClearedBetweenTwoEncoders_HasTheFileTriedAgain()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var film = _h.Film();
        var work = Path.Combine(_h.Library.Root, OptimizePaths.HiddenFolder, "work");
        _h.Tools.EncodeExit = 1;
        FileOutcome outcome;
        try
        {
            _h.Tools.DuringEncode = () =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }
            };
            outcome = await Run(film, choice: WithFallback);
        }
        finally
        {
            File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Single(_h.Tools.Encodes);
        Assert.Equal((OptimizeState.Failed, true), (outcome.Record!.State, outcome.Record.Retry));
        Assert.Contains($"can't write to {work}", outcome.Unwritable, StringComparison.Ordinal);
        Assert.Equal((byte)'O', TempLibrary.First(film.Path!));
    }

    [Fact]
    public void ALookForClosedCaptions_CountsOnlyPicturesInItsStretches_AndNeedsOneInEach()
    {
        const string Captions = "side_datum/atsc_a53_part_4_closed_captions:side_data_type=ATSC A53 Part 4 Closed Captions";
        var look = new OptimizeCaptions([(1, 3), (5, 7)]);

        look.Read("frame|best_effort_timestamp_time=0.96|" + Captions);
        look.Read("frame|best_effort_timestamp_time=3|" + Captions);
        look.Read("frame|best_effort_timestamp_time=N/A|" + Captions);
        look.Read("frame|best_effort_timestamp_time=2|tag:title=Closed Captions");
        look.Read("frame|best_effort_timestamp_time=2.04");
        look.Read(string.Empty);
        Assert.Equal((false, false), (look.Found, look.Complete));

        look.Read("frame|best_effort_timestamp_time=5");
        Assert.Equal((false, true), (look.Found, look.Complete));

        look.Read("frame|best_effort_timestamp_time=6.96|" + Captions);
        Assert.True(look.Found);

        // Read whole, a file needs no times.
        var whole = new OptimizeCaptions(null);
        Assert.False(whole.Complete);
        whole.Read("frame|best_effort_timestamp_time=N/A|" + Captions);
        Assert.Equal((true, true), (whole.Found, whole.Complete));
    }

    [Fact]
    public async Task WithNoEncoderThatKeepsTheClosedCaptions_TheOriginalStays()
    {
        var film = _h.Film();
        _h.Tools.SourceCaptions = true;
        _h.Tools.KeepsCaptions = _ => false;

        var outcome = await Run(film, choice: new EncoderChoice(new OptimizeEncoder("hevc_videotoolbox"), null, null));

        AssertFailed(outcome, film, "lost the closed captions");
        Assert.False(outcome.Record!.Retry);
    }

    [Fact]
    public async Task AFileWithoutClosedCaptions_IsNotLookedAtTwice()
    {
        // The fake shows some on a picture outside the stretches, which reading passes on its way there.
        var film = _h.Film();
        _h.Tools.KeepsCaptions = _ => false;

        Assert.Equal(OptimizeState.Done, (await Run(film)).Record!.State);
        Assert.Single(_h.Tools.Calls, c => c.Contains("-read_intervals"));
    }

    [Theory]
    [InlineData("source", true)]
    [InlineData("output", true)]
    [InlineData(null, false)] // It ran, and showed no picture at all: it would again.
    public async Task ALookForClosedCaptionsThatShowsNothing_KeepsTheOriginal_AndIsMadeAgainOnlyIfItNeverRan(string? neverStarts, bool retry)
    {
        var film = _h.Film();
        _h.Tools.CaptionLookNeverStarts = neverStarts;
        _h.Tools.SourceCaptions = neverStarts is null ? null : true;

        var outcome = await Run(film);

        AssertFailed(outcome, film, "couldn't look for closed captions");
        Assert.Equal(retry, outcome.Record!.Retry);

        // Found out before the encode, where it's the original that can't be looked at.
        Assert.Equal(neverStarts == "output" ? 1 : 0, _h.Tools.Encodes.Count);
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
