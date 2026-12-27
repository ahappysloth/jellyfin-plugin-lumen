using Jellyfin.Plugin.Lumen.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What became of one file.</summary>
/// <param name="Record">What was written to the journal; null when the file was passed over without a trace, to be
/// looked at again next run.</param>
/// <param name="PassedOver">Why it was passed over, when it was.</param>
/// <param name="NoRoom">Whether that was for want of free space on its disk.</param>
/// <param name="Unwritable">Set when Lumen's folder for this file can't be written, saying so: no other file that goes
/// through that folder can be optimized either.</param>
public sealed record FileOutcome(OptimizeRecord? Record, string? PassedOver = null, bool NoRoom = false, string? Unwritable = null);

/// <summary>Stops the whole run: going on would be unsafe or pointless for every file, not just this one.</summary>
public sealed class OptimizeStopException : Exception
{
    public OptimizeStopException(string message)
        : base(message)
    {
    }

    public OptimizeStopException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public OptimizeStopException()
    {
    }
}

/// <summary>
/// Optimizes one file, start to finish. The order is the safety: the new file is written out of Jellyfin's sight, then
/// probed, decoded end to end and checked against the original; only a file that passes all of that <em>and</em> is
/// smaller on disk is put in place, with the move written to the journal first. Anything else (a failed encode, a failed
/// check, a file no smaller, a size that can't be read, a cancel) ends with the work file deleted and the original
/// exactly where and as it was.
/// </summary>
public sealed class OptimizeRunner
{
    /// <summary>The least room left on a disk beyond the new file itself, however small the disk.</summary>
    internal const long LeastReserve = 512L * 1024 * 1024;

    /// <summary>The most room left on a disk beyond the new file itself, however big the disk.</summary>
    internal const long MostReserve = 50L * 1024 * 1024 * 1024;

    private const string NotChosen = "It isn't in the folders of a library the optimizer works in.";

    private static readonly TimeSpan ProbeLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan EncodeQuietLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GrowthCheck = TimeSpan.FromSeconds(1);

    private readonly IOptimizeHost _host;
    private readonly IOptimizeTools _tools;
    private readonly IOptimizeJournal _journal;
    private readonly TimeProvider _time;
    private readonly ILogger<OptimizeRunner> _logger;

    public OptimizeRunner(IOptimizeHost host, IOptimizeTools tools, IOptimizeJournal journal, TimeProvider time, ILogger<OptimizeRunner> logger)
    {
        _host = host;
        _tools = tools;
        _journal = journal;
        _time = time;
        _logger = logger;
    }

    /// <summary>Seam for tests: the free and total bytes of the disk a folder is on; null when it can't be told.</summary>
    internal Func<string, (long Free, long Total)?> DiskSpace { get; set; } = folder =>
    {
        try
        {
            var disk = new DriveInfo(folder);
            return (disk.AvailableFreeSpace, disk.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    };

    /// <summary>Optimizes a file the rules chose.</summary>
    /// <param name="file">The file, as the storage scan saw it.</param>
    /// <param name="settings">The admin's choices.</param>
    /// <param name="choice">The encoder for this run.</param>
    /// <param name="progress">Told how far through the file, 0–100.</param>
    /// <param name="cancellationToken">Stops the encode and its checks; the original is untouched. Once the swap has
    /// begun it runs to its end, so a stop never leaves it half done.</param>
    /// <exception cref="OptimizeStopException">The run can't go on.</exception>
    public Task<FileOutcome> RunAsync(StorageFile file, OptimizeSettings settings, EncoderChoice choice, Action<double> progress, CancellationToken cancellationToken) =>
        RunAsync(file, settings, choice, progress, () => true, cancellationToken);

    /// <summary>Optimizes a file the rules chose, for as long as the optimizer stays turned on and set as it was.</summary>
    /// <param name="file">The file, as the storage scan saw it.</param>
    /// <param name="settings">The admin's choices.</param>
    /// <param name="choice">The encoder for this run.</param>
    /// <param name="progress">Told how far through the file, 0–100.</param>
    /// <param name="stillOn">Whether the optimizer is still turned on in the saved settings, and those are still the
    /// ones this file is being optimized by. Asked before each encode, during it, and last of all before the swap:
    /// once it says no, the file is left exactly as it is.</param>
    /// <param name="cancellationToken">Stops the encode and its checks; the original is untouched.</param>
    /// <exception cref="OptimizeStopException">The run can't go on.</exception>
    public async Task<FileOutcome> RunAsync(StorageFile file, OptimizeSettings settings, EncoderChoice choice, Action<double> progress, Func<bool> stillOn, CancellationToken cancellationToken)
    {
        if (_host.FfmpegPath is not { } ffmpeg || _host.FfprobePath is not { } ffprobe || choice.Encoder is not { } encoder)
        {
            throw new OptimizeStopException(choice.Problem ?? "Jellyfin has no FFmpeg to optimize with.");
        }

        // The scan said which libraries the file is in, and Jellyfin's folders can have changed since: one whose folder
        // has left the libraries the optimizer works in is left alone, though another library still has it.
        if (file.Path is null || !InChosenLibrary())
        {
            return new FileOutcome(null, NotChosen);
        }

        bool InChosenLibrary() => OptimizePaths.Root(file.Path!, _host.LibraryFolders(settings.LibraryIds())) is not null;

        var id = Guid.NewGuid().ToString("N");
        if (OptimizePaths.Plan(file.Path, _host.LibraryFolders(), settings, id) is not { } plan)
        {
            return new FileOutcome(null, "It isn't in one of the libraries' folders.");
        }

        // The scan reads Jellyfin's database, which can be behind the disk: a file that isn't the one the rules judged
        // is left for the next scan.
        if (FileStamp.Of(plan.Source) is not { } stamp || stamp.Size != file.Size)
        {
            return new FileOutcome(null, "It has changed since Jellyfin last read it.");
        }

        // Kept originals pile up beside the new files, so a run left alone would fill the disk Jellyfin and everything
        // else on it write to. The new file is never let grow past the original, so the original's size is the most it
        // can need. Looked at before the file is read: on a disk that stays full, every file comes this way each night.
        // What more room wouldn't settle is named first (a link, or a drive that's offline, may not be the disk meant).
        var replacing = plan.Original is not null;
        var workFolder = Path.GetDirectoryName(plan.Work)!;
        if (!HasRoom(workFolder, stamp.Size))
        {
            return Awaited() is { } waited
                ? new FileOutcome(null, waited, Unwritable: waited)
                : Blocked() is { } otherwise
                ? new FileOutcome(null, otherwise)
                : new FileOutcome(null, "There isn't enough free space on its disk to optimize it and leave some over.", NoRoom: true);
        }

        // The file as it is before the hours of encoding: another one of the same size and date put there meanwhile
        // (a sync or an import that keeps dates) is not the file this encode was made from.
        if (OptimizeFiles.Print(plan.Source) is not { } sourceBefore)
        {
            return new FileOutcome(null, "It couldn't be read.");
        }

        // Taken just before a swap, and on every record from then on: how the two files are known again afterward.
        (string? Source, string? Optimized) prints = default;
        OptimizeDrive? drive = null;
        OptimizeRecord Record(OptimizeState state, string? reason, long optimizedSize = 0, string? used = null, bool retry = false) => new(
            id,
            file.ItemId,
            file.Name,
            plan.Source,
            plan.Final,
            plan.Original,
            plan.Work,
            stamp.Size,
            optimizedSize,
            file.VideoCodec ?? string.Empty,
            settings.Codec,
            used ?? encoder.Name,
            state,
            reason,
            _time.GetUtcNow(),
            Retry: retry,
            SourcePrint: prints.Source,
            OptimizedPrint: prints.Optimized,
            Drive: drive,
            Quality: settings.Quality);

        var probed = await _tools.RunAsync(ffprobe, OptimizeCommand.Probe(plan.Source), null, ProbeLimit, cancellationToken).ConfigureAwait(false);
        var source = probed.Ok ? OptimizeProbe.Parse(probed.Output) : null;
        if (source is null)
        {
            // ffprobe that didn't start, hung, or was killed by the system says nothing about the file: it's tried again.
            return Save(Record(OptimizeState.Failed, probed.Killed ? SystemStopped("ffprobe as it read the file") : "ffprobe couldn't read the file.", retry: probed.Unrun));
        }

        if (source.Marked || OptimizeRules.Rank(source.VideoCodec) >= OptimizeRules.Rank(settings.Codec))
        {
            return Save(Record(OptimizeState.NoSaving, "The file is already optimized."));
        }

        // The rules went by Jellyfin's record of the file, which can be behind the file itself.
        if (OptimizeRules.Unfit(source) is { } unfit)
        {
            return Save(Record(OptimizeState.Failed, unfit));
        }

        if (OptimizeCommand.Unsupported(source, plan.Work) is { } unsupported)
        {
            return Save(Record(OptimizeState.Failed, unsupported));
        }

        // What would stop the new file being put in place is looked for now, not after hours of encoding.
        if (Awaited() is { } awaited)
        {
            return new FileOutcome(null, awaited, Unwritable: awaited);
        }

        if (Blocked() is { } blocked)
        {
            return new FileOutcome(null, blocked);
        }

        // Found out before the hours of encoding, and no reason to hold up the files that go through another folder.
        if (Unwritable(make: true) is { } unusable)
        {
            return new FileOutcome(null, unusable, Unwritable: unusable);
        }

        var keepWork = false;
        try
        {
            // Captions inside the video are in no track the checks below count, and not every encoder keeps them.
            // Looked for before the encode: a file they can't be looked for in would only be encoded for nothing.
            var (captioned, unlooked, stopped) = await CaptionedAsync(ffprobe, plan.Source, source, source, stillOn, cancellationToken).ConfigureAwait(false);
            if (stopped)
            {
                return TurnedOff();
            }

            if (captioned is null)
            {
                // As for a count that can't be made: a look that never ran is made again, and one that ran and showed
                // nothing would do the same another night.
                return Save(Record(OptimizeState.Failed, "Lumen couldn't look for closed captions in the original, so a new file couldn't be shown to keep them. The original was left as it is.", retry: unlooked));
            }

            // The graphics card first, when there is one; then the processor, which takes what the card can't (an odd
            // picture size or format) and gets right what the card got wrong (a result that fails its checks).
            OptimizeEncoder[] attempts = choice.Fallback is { } fallback ? [encoder, fallback] : [encoder];
            OptimizeRecord? failed = null;

            // Whether any attempt ended on something that says nothing about the file (a tool that didn't start, or
            // hung): the file is then tried again whatever became of the attempt after it.
            var passing = false;
            var whole = source;
            var countSettled = source.VideoFrames is not null;

            // The last encoder, when it was FFmpeg that failed with it (or hung) and not a check of what it made.
            OptimizeEncoder? refused = null;
            foreach (var with in attempts)
            {
                // Made a link since the run looked: nothing more is written or deleted through it.
                if (OptimizeFiles.Link(plan.Hidden, plan.Work) is { } redirected)
                {
                    return new FileOutcome(null, $"{redirected} is a link to another folder, so Lumen won't work in it.");
                }

                OptimizeFiles.DiscardWork(plan);
                if (failed is not null && File.Exists(plan.Work))
                {
                    // Something else has the last encoder's file open (a virus scanner, say), or the folder no longer
                    // takes changes: neither says anything about this file.
                    return Save(failed with { Retry = true }) with { Unwritable = Unwritable(make: false) };
                }

                if (!stillOn())
                {
                    return TurnedOff();
                }

                refused = null;

                // Each encoder starts the file's bar, and the timing of it, from nothing: the one before may have got
                // part-way, or hung without getting anywhere.
                progress(0);
                var (encoded, tooBig, off) = await EncodeAsync(ffmpeg, plan, settings, with, source, stamp.Size, progress, stillOn, cancellationToken).ConfigureAwait(false);
                if (off)
                {
                    return TurnedOff();
                }

                if (tooBig)
                {
                    // One encoder's size says nothing of what another made: a file an earlier one got smaller, and
                    // that was stopped by a check that never ran, keeps its other night.
                    return Save(passing
                        ? failed! with { Retry = true }
                        : Record(OptimizeState.NoSaving, "New version was larger.", used: with.Name));
                }

                if (encoded.ExitCode == OptimizeCommand.DamagedSourceExit)
                {
                    // The same frames would be missing whatever encodes it.
                    return Save(Record(OptimizeState.Failed, "Part of the original's video can't be read, so a new file would be missing it. The original was left as it is.", used: with.Name));
                }

                if (!encoded.Ok)
                {
                    // An encoder that turned the file down isn't asked again. One that didn't start, hung, or was
                    // killed by the system says nothing about the file, as with every tool after it: a server where
                    // FFmpeg can't run for a while would otherwise have each file it came to set aside for good.
                    // A killed FFmpeg gave no account of itself: the last thing it printed is only where it had got to.
                    var why = encoded.Stalled
                        ? "FFmpeg stopped responding."
                        : encoded.Killed
                            ? SystemStopped("FFmpeg part-way")
                            : $"FFmpeg couldn't encode the file: {encoded.LastError}";
                    failed = Record(OptimizeState.Failed, why, used: with.Name, retry: encoded.Unrun);
                    Log(with, plan, failed.Reason!);

                    // Said by FFmpeg itself, or seen by the disk once what this encode wrote is off it again (some disks
                    // don't say how big they are). No other encoder would have room either, and it isn't the file.
                    OptimizeFiles.DiscardWork(plan);
                    if (!encoded.Unrun && OutOfSpace(encoded))
                    {
                        return Save(failed with { Reason = "Its disk filled up while it was being optimized, so the original was kept.", Retry = true });
                    }

                    if (!encoded.Unrun && !HasRoom(workFolder, stamp.Size))
                    {
                        return Save(failed with { Reason = $"{why} Its disk has since run short of free space, so it's tried again once there's room.", Retry = true });
                    }

                    passing |= failed.Retry;
                    refused = with;
                    continue;
                }

                // The encode's share of the bar is done, wherever FFmpeg's last report left it: a frame short of the
                // end, as a rule. What comes next reports nothing for a while, and isn't the encode running on.
                progress(OptimizeActivity.EncodeShare);

                // The new file as FFmpeg left it, before its checks: what passes them must be what's swapped in.
                var written = (Size: OptimizeFiles.ActualSize(plan.Work), Print: OptimizeFiles.Print(plan.Work));
                var (output, unprobed, probeKilled) = await ProbeAsync(ffprobe, plan.Work, cancellationToken).ConfigureAwait(false);

                // The original's frames, counted once where its container keeps no count, so the new file's can be held
                // against them. Only now: there's no call for it when the encode didn't get this far. The video's
                // length alone doesn't show frames missing from the middle.
                if (!countSettled && output is not null)
                {
                    var (packets, uncounted, countKilled) = await CountAsync(ffprobe, plan.Source, source.VideoOrdinal, stamp.Size, cancellationToken).ConfigureAwait(false);
                    if (packets is null)
                    {
                        // With no count there'd be only the lengths to go by, and a new file isn't taken on those. A
                        // count that never ran (ffprobe didn't start, or hung) says nothing about the file: it's made
                        // again for the next encoder, and another night. One that ran and gave nothing, or met errors
                        // and so may have stopped short, would do the same whatever encodes the file.
                        var uncountable = countKilled
                            ? SystemStopped("ffprobe as it counted the original's video frames")
                            : "The original's video frames couldn't be counted, so a new file can't be shown to hold all of them. The original was kept.";
                        failed = Record(OptimizeState.Failed, uncountable, used: with.Name, retry: uncounted);
                        Log(with, plan, failed.Reason!);
                        if (uncounted)
                        {
                            passing = true;
                            continue;
                        }

                        return Save(failed);
                    }

                    whole = source with { VideoFrames = packets };
                    countSettled = true;
                }

                var decoded = output is null ? default : await DecodeAsync(ffmpeg, plan.Work, source.Seconds, progress, cancellationToken).ConfigureAwait(false);
                if (OptimizeVerifier.Failure(OptimizeVerifier.Check(whole, output, settings.Codec, decoded.Errors, decoded.Frames)) is { } failure)
                {
                    // A check that couldn't be run (the tool didn't start, or hung) says nothing about the file: it's
                    // tried again, where one that ran and failed is not.
                    // A check the system killed found nothing wrong with the new file, and isn't to read as if it had.
                    var why = probeKilled
                        ? SystemStopped("ffprobe as it read the new file")
                        : decoded.Killed
                            ? SystemStopped("FFmpeg as it checked the new file")
                            : $"The optimized file didn't pass its checks, so the original was kept. {failure}";
                    failed = Record(OptimizeState.Failed, why, used: with.Name, retry: unprobed || decoded.Unrun);
                    passing |= failed.Retry;
                    Log(with, plan, failed.Reason!);
                    continue;
                }

                // Only when there are some to lose.
                if (captioned == true)
                {
                    (var kept, unlooked, stopped) = await CaptionedAsync(ffprobe, plan.Work, output!, source, stillOn, cancellationToken).ConfigureAwait(false);
                    if (stopped)
                    {
                        return TurnedOff();
                    }

                    if (kept != true)
                    {
                        var why = kept == false
                            ? "The new file lost the closed captions the original has inside its video, so the original was kept."
                            : "Lumen couldn't look for closed captions in the new file, so it can't be shown to have kept the original's. The original was kept.";
                        failed = Record(OptimizeState.Failed, why, used: with.Name, retry: unlooked);
                        passing |= failed.Retry;
                        Log(with, plan, failed.Reason!);
                        continue;
                    }
                }

                // As for a file coming out no smaller part-way: this encoder's size, found only once its file was
                // whole, says nothing of the one an earlier encoder made and no check got to run on.
                return Swap(with, written, passing ? failed! with { Retry = true } : null);
            }

            // Before the file is given up on: what failed may be the folder or the encoder, which would fail every file
            // after it the same way. Asked too when this file is tried again as it is: an encoder that hung before the
            // last one failed says nothing about either.
            OptimizeFiles.DiscardWork(plan);
            if (Unwritable(make: false) is { } unwritable)
            {
                return Save(failed! with { Retry = true }) with { Unwritable = unwritable };
            }

            if (refused is not null && !await WorksAsync(refused).ConfigureAwait(false))
            {
                if (refused != encoder && await WorksAsync(encoder).ConfigureAwait(false))
                {
                    // The processor can't take over just now, but the graphics card still does the files it can.
                    return Save(failed! with { Retry = true });
                }

                Save(failed! with { Retry = true });
                throw new OptimizeStopException($"The encoder ({refused.Name}) stopped working part-way through the run, so the run stopped. {failed!.Reason}");
            }

            return Save(passing ? failed! with { Retry = true } : failed!);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // On record, so the next run starts with the files it hasn't tried and comes back to this one after them:
            // a file too long for one night would otherwise be started again every night, ahead of everything else.
            try
            {
                _journal.Save(Paced(Record(OptimizeState.Failed, "The run stopped before this file was finished.", retry: true)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Lumen couldn't note that {Name} was interrupted: {Message}", file.Name, e.Message);
            }

            throw;
        }
        finally
        {
            // Placed, it's no longer here; in every other case, cancel included, it mustn't be left behind. The one
            // exception is a swap that couldn't be completed or put back: recovery wants the file.
            if (!keepWork)
            {
                OptimizeFiles.DiscardWork(plan);
            }
        }

        // Whether an encoder still encodes anything at all.
        async Task<bool> WorksAsync(OptimizeEncoder tried) =>
            (await _tools.RunAsync(ffmpeg, OptimizeEncoders.ProbeCommand(tried), null, OptimizeService.EncoderTestLimit, cancellationToken).ConfigureAwait(false)).Ok;

        // Why the new file couldn't be put in place, or null when nothing is in its way.
        string? Blocked()
        {
            if (replacing && File.Exists(plan.Original))
            {
                return $"An earlier original of it is still kept at {plan.Original}. Delete it or put it back first.";
            }

            if (File.Exists(plan.Final) && !(replacing && OptimizePaths.Same(plan.Final, plan.Source)))
            {
                return $"There's already a file at {plan.Final}.";
            }

            return (OptimizeFiles.Link(plan.Hidden, plan.Work) ?? (replacing ? OptimizeFiles.Link(plan.Hidden, plan.Original!) : null)) is { } link
                ? $"{link} is a link to another folder, so Lumen won't work in it."
                : null;
        }

        // Why Lumen's folder for this file mustn't be made just now, or null when it's there or may be. It's the same
        // for every other file that goes through it.
        string? Awaited()
        {
            // An interrupted swap or Undo has its work file in this folder, or a second copy beside it, and the folder
            // can't be seen: a drive that's offline leaves nothing, or an empty folder, in its place. Made again here it
            // would be on the wrong disk, and recovery would take its being there for what was in it being gone.
            // Whether that file still needs the folder isn't guessed at from what can be read just now; the message
            // says what to do where the folder is gone for good. The folder is the same one however it's reached;
            // where that can't be found out, it's taken to be.
            return !Directory.Exists(workFolder) && _journal.All().Any(r => (r.State == OptimizeState.Swapping || r.Undoing) && OptimizeFiles.SameFolder(Path.GetDirectoryName(r.Work)!, workFolder))
                ? $"Lumen's folder at {workFolder} can't be seen, as when a drive is offline, and an interrupted file is waiting on it. If you removed the folder yourself (and only then), make an empty folder there again."
                : null;
        }

        // Why nothing can be written in Lumen's folder for this file, or null when it can.
        string? Unwritable(bool make)
        {
            string? why;
            try
            {
                if (make)
                {
                    OptimizeFiles.Hide(plan.Hidden);
                    Directory.CreateDirectory(workFolder);
                }

                why = OptimizeFiles.WorkProblem(plan);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                why = e.Message;
            }

            return why is null ? null : $"Jellyfin can't write to {workFolder}: {why}";
        }

        FileOutcome TurnedOff()
        {
            // Noted like a stop: it's tried again, after the files no run has got to yet.
            Save(Record(OptimizeState.Failed, "The optimizer was turned off, or its settings were changed, before this file was finished, so it was left as it is.", retry: true));
            return new FileOutcome(null, "The optimizer was turned off, or its settings were changed.");
        }

        // noSaving: what to record in place of "no saving", when an earlier encoder's file is owed another try.
        FileOutcome Swap(OptimizeEncoder used, (long? Size, string? Print) written, OptimizeRecord? noSaving)
        {
            // On the disk before anything is judged by it.
            if (!OptimizeFiles.Flush(plan.Work) && File.Exists(plan.Work))
            {
                return Save(Record(OptimizeState.Failed, "The optimized file couldn't be written through to the disk, so the original was kept.", used: used.Name, retry: true));
            }

            // The sizes as the disk has them, now that the new file is whole. Only a smaller file goes any further.
            var measured = OptimizeFiles.ActualSize(plan.Work);
            var verdict = OptimizeVerifier.CompareSizes(OptimizeFiles.ActualSize(plan.Source), measured);
            if (verdict != SizeVerdict.Smaller)
            {
                return Save(noSaving ?? Record(OptimizeState.NoSaving, NoSaving(verdict), measured ?? 0, used.Name));
            }

            if (OptimizeFiles.Print(plan.Source) is not { } sourcePrint || OptimizeFiles.Print(plan.Work) is not { } optimizedPrint)
            {
                return Save(Record(OptimizeState.Failed, "The files couldn't be read to tell them apart later, so the original was kept.", measured!.Value, used.Name, retry: true));
            }

            // Neither file is another one than was encoded from, and checked: tried again, as a file not yet tried.
            if (written.Print is null && (written.Size is null || measured == written.Size))
            {
                return Save(Record(OptimizeState.Failed, "The optimized file couldn't be read when it was written, so it can't be shown to be the one that was checked. The original was kept.", measured!.Value, used.Name, retry: true));
            }

            if (measured != written.Size || !string.Equals(optimizedPrint, written.Print, StringComparison.Ordinal))
            {
                return Save(Record(OptimizeState.Failed, "The optimized file changed after it was checked, so the original was kept.", measured!.Value, used.Name, retry: true));
            }

            if (!string.Equals(sourcePrint, sourceBefore, StringComparison.Ordinal))
            {
                return Save(Record(OptimizeState.Failed, "The file changed while it was being optimized, so it was left as it is.", measured!.Value, used.Name, retry: true));
            }

            prints = (sourcePrint, optimizedPrint);
            OptimizeRecord done;
            PlaceResult placed;
            lock (OptimizeFiles.Gate)
            {
                // The last moment a stop or the off switch is heeded: from here the swap runs to its end.
                cancellationToken.ThrowIfCancellationRequested();
                if (!stillOn())
                {
                    return TurnedOff();
                }

                // An encode is long enough for the folder to have left the chosen libraries meanwhile.
                if (!InChosenLibrary())
                {
                    return new FileOutcome(null, NotChosen);
                }

                // On record before a file moves: if Jellyfin stops mid-swap, this is how the next start finds the
                // original.
                drive = plan.Original is null ? null : OptimizeFiles.Drive(plan.Source);
                Save(Record(OptimizeState.Swapping, null, measured!.Value, used.Name));
                placed = OptimizeFiles.Place(plan, stamp, measured.Value, drive);
                if (placed.Stranded)
                {
                    keepWork = true;
                    try
                    {
                        _journal.Save(Record(OptimizeState.Swapping, placed.Problem, measured.Value, used.Name));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // The record already there says the same without the reason.
                    }

                    throw new OptimizeStopException(placed.Problem!);
                }

                done = placed.Placed
                    ? Record(OptimizeState.Done, null, placed.OptimizedSize!.Value, used.Name)
                    : placed.Problem is not null
                        ? Record(OptimizeState.Failed, placed.Problem, placed.OptimizedSize ?? 0, used.Name)
                        : noSaving ?? Record(OptimizeState.NoSaving, NoSaving(placed.Verdict), placed.OptimizedSize ?? 0, used.Name);

                // As it was saved: a try that is to be made again may have been given its wait.
                done = Save(done).Record!;
            }

            if (placed.Placed)
            {
                Notify(plan);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Lumen optimized {Name}: {Before} to {After} bytes with {Encoder}", file.Name, stamp.Size, done.OptimizedSize, used.Name);
                }
            }

            return new FileOutcome(done);
        }
    }

    /// <summary>Whether there'd be room to make a file again once its original is back and the optimized one deleted.</summary>
    internal bool HasRoomAgain(OptimizeRecord record) =>
        HasRoom(Path.GetDirectoryName(record.Work)!, record.SourceSize - record.OptimizedSize);

    /// <summary>What's left free on a disk of this size: 5% of it, within bounds.</summary>
    private static long Reserve(long total) => Math.Clamp(total / 20, LeastReserve, MostReserve);

    // The folder itself, or the nearest one above it there is: the disk it would be made on.
    private static string Existing(string folder)
    {
        while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is { Length: > 0 } above)
        {
            folder = above;
        }

        return folder;
    }

    // Killed outright, the tool gave no account of itself, and what it last printed is only where it had got to.
    private static string SystemStopped(string what) => $"The system stopped {what}, most often because the server ran short of memory or was restarting.";

    // The system's own words for a full disk or quota, which FFmpeg passes on.
    private static bool OutOfSpace(ToolResult result) =>
        result.Errors.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) || result.Errors.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase);

    private static string NoSaving(SizeVerdict verdict) => verdict switch
    {
        SizeVerdict.Larger => "New version was larger.",
        SizeVerdict.Equal => "New version was the same size.",
        _ => "The file sizes couldn't be read to compare them.",
    };

    // Room for a new file as big as the original, and the reserve on top. A disk that doesn't say how big it is holds
    // nothing up: some network and FUSE mounts answer 0 for both, which isn't a full disk.
    private bool HasRoom(string folder, long size) =>
        DiskSpace(Existing(folder)) is not { Total: > 0 } disk || disk.Free >= size + Reserve(disk.Total);

    private void Log(OptimizeEncoder with, OptimizePlan plan, string why)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Lumen optimizer: {Encoder} didn't do for {Path}: {Why}", with.Name, plan.Source, why);
        }
    }

    private async Task<(ToolResult Result, bool TooBig, bool Off)> EncodeAsync(
        string ffmpeg,
        OptimizePlan plan,
        OptimizeSettings settings,
        OptimizeEncoder with,
        MediaFacts source,
        long sourceSize,
        Action<double> progress,
        Func<bool> stillOn,
        CancellationToken cancellationToken)
    {
        var job = new OptimizeJob(plan.Source, plan.Work, settings.Codec, with, source.BitDepth, _host.Threads, settings.Codec, source.VideoOrdinal, source.SubtitleCodecs, settings.Quality);
        var reader = new OptimizeProgress();
        var frames = source.VideoFrames ?? ((source.VideoSeconds ?? source.Seconds) * source.FrameRate);
        var grown = false;
        var off = false;
        var looked = _time.GetTimestamp();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var result = await _tools.RunAsync(
                ffmpeg,
                OptimizeCommand.Build(job),
                line =>
                {
                    // The encode is most of the work; the decode check takes the rest of the bar.
                    if (reader.ReadShare(line, source.Seconds, frames) is { } share)
                    {
                        progress(share * OptimizeActivity.EncodeShare);
                    }

                    // Once it's as big as the original it can't save anything: no reason to finish it. Looked at by
                    // the clock, not by what FFmpeg reports, so a file with no usable timestamps is watched too.
                    if (grown || off || (line.StartsWith("progress=", StringComparison.Ordinal) is false && _time.GetElapsedTime(looked) < GrowthCheck))
                    {
                        return;
                    }

                    looked = _time.GetTimestamp();
                    if (!stillOn())
                    {
                        // Turned off, or set another way, and saved: the encode ends now rather than hours from now.
                        off = true;
                        stop.Cancel();
                    }
                    else if (FileStamp.Of(plan.Work) is { } work && work.Size >= sourceSize)
                    {
                        grown = true;
                        stop.Cancel();
                    }
                },
                EncodeQuietLimit,
                stop.Token).ConfigureAwait(false);
            return (result, false, false);
        }
        catch (OperationCanceledException) when ((grown || off) && !cancellationToken.IsCancellationRequested)
        {
            return (new ToolResult(ToolResult.NotRun, string.Empty, string.Empty, 0, false), grown, off);
        }
    }

    /// <summary>What ffprobe says of a file (null when it can't read it), and whether it never got to say: it didn't
    /// start, or hung.</summary>
    private async Task<(MediaFacts? Facts, bool Unrun, bool Killed)> ProbeAsync(string ffprobe, string path, CancellationToken cancellationToken)
    {
        var result = await _tools.RunAsync(ffprobe, OptimizeCommand.Probe(path), null, ProbeLimit, cancellationToken).ConfigureAwait(false);
        return (result.Ok ? OptimizeProbe.Parse(result.Output) : null, result.Unrun, result.Killed);
    }

    /// <summary>How many packets a file's video has, and whether ffprobe never got to say: it didn't start, or hung.
    /// Null when it couldn't say, and also when it met errors on the way: such a count may have stopped short of the
    /// end, and a new file missing the same frames would then pass as whole. It prints nothing until it has read the
    /// whole file, so the wait allowed grows with the file.</summary>
    private async Task<(long? Packets, bool Unrun, bool Killed)> CountAsync(string ffprobe, string path, int videoOrdinal, long size, CancellationToken cancellationToken)
    {
        const double SlowestBytesPerSecond = 20d * 1024 * 1024;
        var limit = ProbeLimit + TimeSpan.FromSeconds(size / SlowestBytesPerSecond);
        var result = await _tools.RunAsync(ffprobe, OptimizeCommand.CountFrames(path, videoOrdinal), null, limit, cancellationToken).ConfigureAwait(false);
        return (result.Ok && result.ErrorLines == 0 ? OptimizeProbe.Packets(result.Output) : null, result.Unrun, result.Killed);
    }

    /// <summary>
    /// Whether a file has closed captions inside its video; null when that couldn't be found out, with whether it's
    /// worth asking again. A few stretches are looked at first. Where one of the original's had no picture to look at,
    /// or a new file shows none of the captions the original has, the whole file is read before anything is said of it.
    /// </summary>
    /// <param name="ffprobe">ffprobe's path.</param>
    /// <param name="path">The file.</param>
    /// <param name="facts">What ffprobe said of it.</param>
    /// <param name="original">What it said of the original (itself, for the original): the same moments are looked at in
    /// both.</param>
    /// <param name="stillOn">Whether the optimizer is still turned on: reading a whole file can take long.</param>
    /// <param name="cancellationToken">Stops ffprobe.</param>
    private async Task<(bool? Captioned, bool Unrun, bool Off)> CaptionedAsync(string ffprobe, string path, MediaFacts facts, MediaFacts original, Func<bool> stillOn, CancellationToken cancellationToken)
    {
        var stretches = OptimizeCommand.CaptionStretches(original, facts.StartSeconds);
        var (captions, result, off) = await Look(stretches).ConfigureAwait(false);
        var whole = !off && !captions.Found && !result.Unrun && (!captions.Complete || !result.Ok || !ReferenceEquals(facts, original));
        if (whole)
        {
            (captions, result, off) = await Look(null).ConfigureAwait(false);
        }

        if (captions.Found || off)
        {
            return (captions.Found ? true : null, false, off);
        }

        // Errors printed on the way are no matter: starting in the middle of a file commonly prints some. But ffprobe
        // ends as if all was well where reading broke off (a share that dropped out): no captions up to there says
        // nothing of the rest, and another night may get through.
        const double Enough = 0.9;
        if (whole && result.Ok && captions.Complete && (facts.VideoSeconds ?? facts.Seconds) is { } length && !(captions.Last >= facts.StartSeconds + (length * Enough)))
        {
            return (null, true, false);
        }

        return (result.Ok && captions.Complete ? false : null, result.Unrun, false);

        async Task<(OptimizeCaptions Captions, ToolResult Result, bool Off)> Look(IReadOnlyList<(double From, double To)>? parts)
        {
            var reader = new OptimizeCaptions(parts);
            var turnedOff = !stillOn();
            var none = new ToolResult(ToolResult.NotRun, string.Empty, string.Empty, 0, false);
            if (turnedOff)
            {
                return (reader, none, true);
            }

            var looked = _time.GetTimestamp();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                var done = await _tools.RunAsync(
                    ffprobe,
                    OptimizeCommand.LookForCaptions(path, facts.VideoOrdinal, parts),
                    line =>
                    {
                        if (reader.Found || turnedOff)
                        {
                            return;
                        }

                        reader.Read(line);
                        if (_time.GetElapsedTime(looked) >= GrowthCheck)
                        {
                            looked = _time.GetTimestamp();
                            turnedOff = !stillOn();
                        }

                        // One picture with captions answers it: the rest of a long file needn't be read.
                        if (reader.Found || turnedOff)
                        {
                            stop.Cancel();
                        }
                    },
                    EncodeQuietLimit,
                    stop.Token).ConfigureAwait(false);

                // Once more at the end: what isn't found with settings that no longer hold isn't held against the file.
                return (reader, done, turnedOff || !stillOn());
            }
            catch (OperationCanceledException) when ((reader.Found || turnedOff) && !cancellationToken.IsCancellationRequested)
            {
                return (reader, none, turnedOff);
            }
        }
    }

    /// <summary>What a full decode found: how many errors it printed (null when it didn't run to the end), how many
    /// video frames it counted (null when it didn't say), and whether it never ran properly: it didn't start, or hung.</summary>
    private async Task<(int? Errors, long? Frames, bool Unrun, bool Killed)> DecodeAsync(string ffmpeg, string path, double? seconds, Action<double> progress, CancellationToken cancellationToken)
    {
        var reader = new OptimizeProgress();
        const double checkShare = 100 - OptimizeActivity.EncodeShare;
        var result = await _tools.RunAsync(
            ffmpeg,
            OptimizeCommand.DecodeCheck(path),
            line =>
            {
                if (reader.Read(line) is { } at && seconds is > 0)
                {
                    progress(OptimizeActivity.EncodeShare + Math.Min(checkShare, at / seconds.Value * checkShare));
                }
            },
            EncodeQuietLimit,
            cancellationToken).ConfigureAwait(false);
        return (result.Ok ? result.ErrorLines : null, reader.Frames, result.Unrun, result.Killed);
    }

    private FileOutcome Save(OptimizeRecord record)
    {
        try
        {
            record = Paced(record);
            _journal.Save(record);
            return new FileOutcome(record);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Without the journal nothing may be moved, and what was moved is found again from the record already
            // written when Jellyfin next starts.
            throw new OptimizeStopException($"Lumen couldn't write its optimizer history, so it stopped: {e.Message}", e);
        }
    }

    // A file that keeps ending in a failure that has it tried again is, after a few in a row, left a while.
    private OptimizeRecord Paced(OptimizeRecord record) => OptimizeRules.Paced(record, _journal.All());

    private void Notify(OptimizePlan plan)
    {
        try
        {
            _host.FileChanged(plan.Final);
            if (plan.Original is not null && !string.Equals(plan.Final, plan.Source, StringComparison.Ordinal))
            {
                _host.FileChanged(plan.Source);
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
        {
            // Jellyfin finds the change at its next library scan instead.
            _logger.LogWarning("Lumen couldn't tell Jellyfin that {Path} changed: {Message}", plan.Final, e.Message);
        }
    }
}
