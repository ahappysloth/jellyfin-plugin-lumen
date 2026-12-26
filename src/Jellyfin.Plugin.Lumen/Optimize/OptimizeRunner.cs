using Jellyfin.Plugin.Lumen.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What became of one file.</summary>
/// <param name="Record">What was written to the journal; null when the file was passed over without a trace, to be
/// looked at again next run.</param>
/// <param name="PassedOver">Why it was passed over, when it was.</param>
/// <param name="NoRoom">Whether that was for want of free space on its disk.</param>
public sealed record FileOutcome(OptimizeRecord? Record, string? PassedOver = null, bool NoRoom = false);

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
        if (DiskSpace(Existing(workFolder)) is { } disk && disk.Free < stamp.Size + Reserve(disk.Total))
        {
            return Blocked() is { } otherwise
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
            OptimizedPrint: prints.Optimized);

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
        if (Blocked() is { } blocked)
        {
            return new FileOutcome(null, blocked);
        }

        try
        {
            OptimizeFiles.Hide(plan.Hidden);
            Directory.CreateDirectory(workFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new OptimizeStopException($"Jellyfin can't write to {plan.Hidden}: {e.Message}", e);
        }

        var keepWork = false;
        try
        {
            // The graphics card first, when there is one; then the processor, which takes what the card can't (an odd
            // picture size or format) and gets right what the card got wrong (a result that fails its checks).
            OptimizeEncoder[] attempts = choice.Fallback is { } fallback ? [encoder, fallback] : [encoder];
            OptimizeRecord? failed = null;

            // Whether any attempt ended on something that says nothing about the file (a tool that didn't start, or
            // hung): the file is then tried again whatever became of the attempt after it.
            var passing = false;
            var whole = source;
            var countSettled = source.VideoFrames is not null;
            foreach (var with in attempts)
            {
                // Made a link since the run looked: nothing more is written or deleted through it.
                if (OptimizeFiles.Link(plan.Hidden, plan.Work) is { } redirected)
                {
                    return new FileOutcome(null, $"{redirected} is a link to another folder, so Lumen won't work in it.");
                }

                OptimizeFiles.DiscardWork(plan);
                if (!stillOn())
                {
                    return TurnedOff();
                }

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
                    passing |= failed.Retry;
                    Log(with, plan, failed.Reason!);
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

                // As for a file coming out no smaller part-way: this encoder's size, found only once its file was
                // whole, says nothing of the one an earlier encoder made and no check got to run on.
                return Swap(with, written, passing ? failed! with { Retry = true } : null);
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

            if ((OptimizeFiles.Link(plan.Hidden, plan.Work) ?? (replacing ? OptimizeFiles.Link(plan.Hidden, plan.Original!) : null)) is { } link)
            {
                return $"{link} is a link to another folder, so Lumen won't work in it.";
            }

            // A file interrupted on its way to another folder is waiting on its work file in this folder, and the folder
            // can't be seen: a drive that's offline leaves an empty folder in its place. Made again here it would be on
            // the wrong disk, and recovery would take the folder being there for that work file being gone. (A file
            // replaced in the library isn't settled by whether this folder is there, and holds nothing up.) The folder
            // is the same one however it's reached; where that can't be found out, it's taken to be.
            return !Directory.Exists(workFolder) && _journal.All().Any(r => r is { State: OptimizeState.Swapping, Original: null } && OptimizeFiles.SameFolder(Path.GetDirectoryName(r.Work)!, workFolder))
                ? $"Lumen's folder at {workFolder} can't be seen, as when a drive is offline, and an interrupted file is waiting on it."
                : null;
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
                Save(Record(OptimizeState.Swapping, null, measured!.Value, used.Name));
                placed = OptimizeFiles.Place(plan, stamp, measured.Value);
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

    private static string NoSaving(SizeVerdict verdict) => verdict switch
    {
        SizeVerdict.Larger => "New version was larger.",
        SizeVerdict.Equal => "New version was the same size.",
        _ => "The file sizes couldn't be read to compare them.",
    };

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
        var job = new OptimizeJob(plan.Source, plan.Work, settings.Codec, with, source.BitDepth, _host.Threads, settings.Codec, source.VideoOrdinal, source.SubtitleCodecs);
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
