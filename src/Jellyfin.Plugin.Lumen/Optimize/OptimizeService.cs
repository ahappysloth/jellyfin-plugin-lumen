using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>
/// The optimizer as the settings page and the scheduled task see it: a run over the files the rules choose, what it has
/// done so far, and the two things an admin can do about a finished file (put the original back, or delete it).
/// </summary>
public sealed class OptimizeService
{
    /// <summary>How many results the page is shown.</summary>
    public const int RecentCount = 25;

    /// <summary>How many of a file's last tries are listed. A file that keeps being cut short is tried for good, and the
    /// page asks for this every few seconds during a run.</summary>
    public const int TriesListed = 6;

    /// <summary>How many originals of files since replaced one question names. What's asked about is what's deleted,
    /// so no more than can be read in one dialog.</summary>
    public const int ReplacedPerQuestion = 10;

    /// <summary>How long the original of a file since replaced is held after the admin agrees to delete it. Lumen
    /// never checked the file that replaced its own, and something else (an importer) may still be changing it: for
    /// this long the agreement can be taken back, and the original goes only if that same file is still there after.</summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromDays(1);

    /// <summary>How long a test encode may say nothing before it's taken to hang.</summary>
    internal static readonly TimeSpan EncoderTestLimit = TimeSpan.FromSeconds(30);

    /// <summary>How long Jellyfin is given to see a file that was moved back, before its not being in a scan means it's gone.</summary>
    internal static readonly TimeSpan SeenAgainWithin = TimeSpan.FromDays(1);

    /// <summary>How long after an Undo a run waits for Jellyfin to see the original is back, when it's to be tried again.
    /// Jellyfin itself waits a minute or so after a file changed before it reads it.</summary>
    internal static readonly TimeSpan BackWithin = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan BackCheck = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PlaybackCheck = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ScanCheck = TimeSpan.FromSeconds(1);

    private readonly ILumenConfigReader _config;
    private readonly StorageReportService _storage;
    private readonly IOptimizeJournal _journal;
    private readonly IOptimizeHost _host;
    private readonly IOptimizeTools _tools;
    private readonly OptimizeRunner _runner;
    private readonly OptimizeActivity _activity;
    private readonly TimeProvider _time;
    private readonly ILogger<OptimizeService> _logger;

    // Originals kept after all whose record couldn't be written just then. None is deleted while this is running,
    // whatever the journal still says, and each run tries the write again.
    private readonly HashSet<string> _keptUnsaved = new(StringComparer.Ordinal);

    // The presses of Undo and "keep after all" being dealt with right now. Deleting many originals holds the gate
    // throughout, and a press waits for it: without this the very original it's for could be deleted while it waits.
    private readonly ConcurrentDictionary<Asking, bool> _asked = new();

    // The last scan's files by path, made when first needed.
    private ScannedSizes? _sizes;

    public OptimizeService(
        ILumenConfigReader config,
        StorageReportService storage,
        IOptimizeJournal journal,
        IOptimizeHost host,
        IOptimizeTools tools,
        OptimizeRunner runner,
        OptimizeActivity activity,
        TimeProvider time,
        ILogger<OptimizeService> logger)
    {
        _config = config;
        _storage = storage;
        _journal = journal;
        _host = host;
        _tools = tools;
        _runner = runner;
        _activity = activity;
        _time = time;
        _logger = logger;
    }

    /// <summary>Why a file that isn't among the latest is listed.</summary>
    private enum Older
    {
        /// <summary>It isn't: nothing is left to do with it.</summary>
        Settled,
        Interrupted,
        Failed,
        Waiting,

        /// <summary>It can be undone or tried again, and is listed only on asking.</summary>
        Usable,
    }

    /// <summary>Seam for tests, whose made-up files are a few bytes: the smallest file a run takes on.</summary>
    internal long MinSize { get; set; } = OptimizeRules.MinSize;

    /// <summary>Gets or sets how many processors Jellyfin may use, a container's limit included; a test sets its own.</summary>
    internal int Processors { get; set; } = Environment.ProcessorCount;

    /// <summary>What the optimizer is doing and has done.</summary>
    /// <param name="all">Whether to list every file with a result that can still be undone or tried again, however old,
    /// and not just the latest files.</param>
    public OptimizeStatusDto Status(bool all = false)
    {
        var now = _activity.Snapshot();
        var records = _journal.All();
        var kept = records.Where(r => r.OriginalKept).ToList();
        var held = kept.Where(r => r.Held).ToList();
        var copies = records.Where(r => r.Copy).ToList();

        // A file optimized again after an upgrade is one file, and what it took before and takes after is what its last
        // time says. An original still kept from an earlier time is only something extra on the disk for now, which
        // the kept originals count. One whose optimized file has since been replaced, as a later result for a file of
        // another size shows, isn't there any more and doesn't count at all.
        var inPlace = new Dictionary<string, OptimizeRecord>(OptimizePaths.Comparer);
        foreach (var record in records.Where(r => r.State != OptimizeState.Swapping && !r.Undoing))
        {
            if (record.State == OptimizeState.Done && !record.Copy)
            {
                // By where the optimized file is: its name can differ from the original's.
                inPlace[record.Final] = record;
            }
            else if (inPlace.TryGetValue(record.Source, out var done) && done.OptimizedSize != record.SourceSize)
            {
                inPlace.Remove(record.Source);
            }
        }

        // A swap (or an Undo) that's open while nothing is running is one that was interrupted: shown, with where its
        // original is.
        var open = now.Running ? [] : records.Where(Open).ToList();

        // One a run is making right now isn't a result yet: until it is, the file stands as the try before it left it.
        var shown = records.Where(r => r.State != OptimizeState.Swapping || !now.Running).ToList();
        var newest = Newest(shown);
        var gone = Gone(newest.Values);
        bool Retryable(OptimizeRecord r) => CanRetry(r) && newest[r.Source].Id == r.Id && !gone.Contains(r.Id);

        // Only a file's newest result says what is to become of it.
        bool Pending(OptimizeRecord r) => r.Retry && newest[r.Source].Id == r.Id && !gone.Contains(r.Id);

        var settings = OptimizeSettings.From(_config.Current);
        var chosen = new Lazy<IReadOnlyList<string>>(() => _host.LibraryFolders(settings.LibraryIds()));

        // An Undo that was cut off reads as what it is, an interrupted job with its original still kept, and Undo on
        // it carries it through.
        static OptimizeState Shown(OptimizeRecord r) => r.Undoing ? OptimizeState.Swapping : r.State;

        // By file: a failure means little without the try that came after it. A file's tries are in the order they were
        // made, as for Newest, and not by when their record last changed: undoing an older one doesn't make it the last.
        var files = shown.AsEnumerable().Reverse()
            .GroupBy(r => r.Source, OptimizePaths.Comparer)
            .Select(tries => tries.ToList())
            .OrderByDescending(tries => tries.Max(r => r.At))
            .ToList();

        // Newer results don't push off the page what the admin is told of or may have to act on: an interrupted file,
        // and up to as many again of those that failed, and of those that wait to be tried again. The rest that
        // something can still be done with is listed on asking.
        Older Kind(List<OptimizeRecord> tries)
        {
            if (tries.Exists(Open))
            {
                return Older.Interrupted;
            }

            if (Pending(tries[0]))
            {
                return Older.Waiting;
            }

            if (tries[0].State == OptimizeState.Failed && !gone.Contains(tries[0].Id))
            {
                return Older.Failed;
            }

            return tries.Exists(r => Undoable(r) || Retryable(r)) ? Older.Usable : Older.Settled;
        }

        var older = files.Skip(RecentCount).ToLookup(Kind);
        var listed = files.Take(RecentCount)
            .Concat(older[Older.Interrupted])
            .Concat(older[Older.Failed].Take(all ? int.MaxValue : RecentCount))
            .Concat(older[Older.Waiting].Take(all ? int.MaxValue : RecentCount))
            .Concat(older[Older.Usable].Take(all ? int.MaxValue : 0))
            .ToList();
        var more = Math.Min(files.Count, RecentCount) + older.Where(kind => kind.Key != Older.Settled).Sum(kind => kind.Count()) - listed.Count;

        // What the last run said comes after an interrupted file, not in place of it: that file may be why the run
        // left others for next time, which only its message says.
        var message = !_journal.Usable
            ? "Lumen can't read its optimizer history, so the optimizer is off. Check the file lumen/optimize.json in Jellyfin's data folder."
            : open.Count > 0
                ? ((open.Count == 1 ? "1 file was" : $"{open.Count} files were") + " interrupted part-way and will be put right at the next run. " + $"{open[0].Reason} {now.Message}".Trim()).TrimEnd()
                : now.Message;
        return new OptimizeStatusDto(
            now.Running,
            now.Paused,
            now.Current,
            now.Percent,
            now.SecondsLeft,
            now.Done,
            now.Total,
            message,
            new OptimizeDoneDto(
                inPlace.Count,
                inPlace.Values.Sum(r => r.Saved),
                kept.Count,
                kept.Sum(r => r.SourceSize),
                copies.Count,
                copies.Sum(r => r.OptimizedSize),
                shown.Count(Undoable),
                open.Count,
                shown.Count(Retryable),
                SetOf(kept.Where(r => !r.Held)),
                held.Count,
                held.Sum(r => r.SourceSize),
                held.Count > 0 ? held.Min(r => r.OriginalDueAt) : null,
                inPlace.Values.Sum(r => r.SourceSize),
                inPlace.Values.Sum(r => r.OptimizedSize)),
            listed
                .SelectMany(tries => tries.Where((r, i) => i < TriesListed || Undoable(r) || Open(r)), (tries, r) => new OptimizeResultDto(
                    r.Id,
                    r.ItemId,
                    r.Name,
                    Shown(r).ToString(),
                    r.SourceSize,
                    r.OptimizedSize,
                    Retryable(r) ? r.Reason : OptimizeRules.Unpaced(r.Reason),
                    r.At,
                    Undoable(r),
                    r.OriginalKept || r.Undoing,
                    Pending(r),
                    Retryable(r),
                    r.OriginalKept && !r.Held && r.OriginalDueAt > _time.GetUtcNow() ? r.OriginalDueAt : null,
                    tries[^1].Id,
                    tries.Count,
                    gone.Contains(r.Id),
                    r.Quality ?? OptimizeSettings.Standard,
                    RedoProblem(r, newest, settings, chosen) is null))
                .ToList(),
            more,
            _storage.LastScan()?.At);
    }

    /// <summary>How many kept originals are already past a number of days, and their bytes: what the next run would
    /// delete with that number saved, for the admin to be asked before it is. An original that would be kept all the same
    /// (its file has since changed, say) is counted: that's only known by reading the files. Null when the history
    /// can't be read: there may be any number.</summary>
    /// <param name="days">The days originals would be kept.</param>
    public OptimizeDueDto? OriginalsDue(int days)
    {
        if (!_journal.Usable)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        var kept = Math.Clamp(days, 1, OptimizeSettings.MaxOriginalsDays);

        // Only the ones on record as kept. A run puts records right before it deletes by age, but what that turns up (an
        // original that was only out of reach, or whose interrupted Undo couldn't be finished) is left alone for some
        // days first (OptimizeFiles.SparedUntil), and the page says until when.
        var due = _journal.All().Where(r => PastDays(r, kept, now)).ToList();
        return new OptimizeDueDto(due.Count, due.Sum(r => r.SourceSize));
    }

    /// <summary>
    /// One run: put right anything interrupted, delete originals past the days the admin chose, then optimize the
    /// rules' candidates one at a time, the most to save first, waiting while anyone is watching. With the optimizer
    /// turned off it optimizes nothing, and only puts right a swap that was interrupted while it was on.
    /// </summary>
    /// <param name="progress">Told how far through the run, 0–100.</param>
    /// <param name="cancellationToken">Stops the run; a file being encoded is left as it was.</param>
    public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var settings = OptimizeSettings.From(_config.Current);
        if (!settings.Enabled && !Interrupted())
        {
            // Nothing to optimize or put right; but a record a past run left out of line with the disk (an original
            // whose drive was offline when it looked) is corrected, which changes no file.
            if (_journal.Usable && !_activity.Snapshot().Running)
            {
                Reconcile();
                FinishHeld(cancellationToken);
            }

            return;
        }

        if (!_activity.TryBegin())
        {
            return;
        }

        string? message = null;
        try
        {
            message = await RunAsync(settings, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OptimizeStopException e)
        {
            message = e.Message;
            _logger.LogWarning("Lumen optimizer stopped: {Message}", e.Message);
        }
        catch (OperationCanceledException)
        {
            message = "Stopped. The file it was working on was left as it was.";
            throw;
        }
        catch (Exception e)
        {
            message = "The optimizer stopped on an error. Jellyfin's log has the details.";
            _logger.LogError(e, "Lumen optimizer failed");
            throw;
        }
        finally
        {
            _activity.End(message);
        }
    }

    /// <summary>Whether a swap or an Undo is on record as begun and not finished, and nothing is running that could
    /// be doing it.</summary>
    public bool Interrupted() => _journal.Usable && !_activity.Snapshot().Running && _journal.All().Any(Open);

    /// <summary>
    /// Puts a finished file's original back. Works whether or not the optimizer is turned on: it's the way back from
    /// what the optimizer did, and turning it off is often the first thing an admin does on wanting one.
    /// </summary>
    /// <returns>Whether there is such a file, and why it couldn't be undone (null when it was).</returns>
    public (bool Found, string? Problem) Undo(string id) => PutBack(id, again: false);

    /// <summary>Marks a file that failed, saved nothing or was undone to be tried again at the next run.</summary>
    /// <returns>Whether there is such a result, and why it can't be tried again (null when it will be).</returns>
    public (bool Found, string? Problem) Retry(string id)
    {
        lock (OptimizeFiles.Gate)
        {
            if (_journal.Find(id) is not { } record)
            {
                return (false, null);
            }

            if (record.State is not (OptimizeState.Failed or OptimizeState.NoSaving or OptimizeState.Undone))
            {
                return (true, "Only a file that failed, saved nothing or was undone can be tried again.");
            }

            // History goes by the newest result for a file: marking an older one would change nothing.
            if (Newest()[record.Source].Id != record.Id)
            {
                return (true, "There's a newer result for this file. Reload the page to see it.");
            }

            if (Gone([record]).Count > 0)
            {
                return (true, "That file has since left your library or been replaced, so there's nothing to try again.");
            }

            // One already to be tried again, but waiting its week, is tried at the next run instead.
            return (true, record.Retry && record.RetryAfter is null
                ? null
                : Save(record with { Retry = true, RetryAfter = null, Reason = OptimizeRules.Unpaced(record.Reason) }, "It will be tried again"));
        }
    }

    /// <summary>
    /// Puts a finished file's original back and marks it to be tried again, for a run to make it anew at the quality
    /// saved now. Refused, with nothing changed, where that run would leave it alone.
    /// </summary>
    /// <param name="id">The result's id.</param>
    /// <param name="cancellationToken">Stops the encoder's test, with nothing changed.</param>
    /// <returns>Whether there is such a file, and why it can't be made again (null when it will be).</returns>
    public async Task<(bool Found, string? Problem)> RedoAsync(string id, CancellationToken cancellationToken)
    {
        // As for Undo: a run about to delete this original looks for it.
        using var asking = new Asking(_asked, id);
        if (_journal.Find(id) is null)
        {
            return (false, null);
        }

        // The optimized file goes, so whether there's an encoder to make another with is seen first: a run without
        // one stops before any file. Not under the gate, since the test can take a while.
        var tried = OptimizeSettings.From(_config.Current);
        var encoder = _activity.Snapshot().Running ? null : await ChooseEncoderAsync(tried, cancellationToken).ConfigureAwait(false);
        lock (OptimizeFiles.Gate)
        {
            var settings = OptimizeSettings.From(_config.Current);
            if (_journal.Find(id) is not { } record)
            {
                return (false, null);
            }

            // Seen before the test or now: a run that has ended meanwhile was refused for all the same.
            if (encoder is null || _activity.Snapshot().Running)
            {
                return (true, WhileRunning(record));
            }

            var problem = RedoProblem(record, Newest(), settings, new Lazy<IReadOnlyList<string>>(() => _host.LibraryFolders(settings.LibraryIds())))
                ?? (_runner.HasRoomAgain(record) ? null : "There isn't enough free space on its disk to make it again, so nothing was changed.")
                ?? encoder switch
                {
                    { Encoder: null } => $"{encoder.Problem} Nothing was changed.",
                    { } when Shaping(settings) == Shaping(tried) => null,
                    _ => "The optimizer's settings were just changed, so nothing was done. Try again.",
                };
            return problem is null ? PutBack(id, again: true) : (true, problem);
        }
    }

    /// <summary>
    /// Deletes kept originals, freeing their space: one file's, or all of them. Works whether or not the optimizer is
    /// turned on, like <see cref="Undo"/>.
    /// </summary>
    /// <param name="id">One result's id; every kept original when null.</param>
    /// <param name="set">For all of them: the <see cref="OptimizeDoneDto.OriginalsSet"/> the admin was shown and agreed
    /// to. When the originals kept now aren't exactly those, nothing is deleted.</param>
    /// <param name="skipReplaced">How many originals of replaced files the admin was already asked about and kept:
    /// the answer names the ones after those.</param>
    /// <returns>How many were deleted, the bytes freed, why any were kept, and which were kept only because their
    /// file was since replaced in the library (to be asked about by name); null when the kept originals have
    /// changed.</returns>
    public OptimizeDeletedDto? DeleteOriginals(string? id, string? set = null, int skipReplaced = 0)
    {
        lock (OptimizeFiles.Gate)
        {
            if (_activity.Snapshot().Running)
            {
                return new OptimizeDeletedDto(0, 0, ["Stop the optimizer first."]);
            }

            // Not the ones already held to be deleted: those were agreed to, and go (or are kept) at their time.
            var kept = _journal.All().Where(r => r.OriginalKept && !r.Held && (id is null || r.Id == id)).ToList();
            if (id is null && set is not null && !string.Equals(set, SetOf(kept), StringComparison.Ordinal))
            {
                return null;
            }

            var problems = new List<string>();
            var replaced = new List<OptimizeReplacedDto>();
            var (count, bytes) = DeleteOriginals(kept, problems, CancellationToken.None, replaced);

            // Asked for back while this was going, however late: it isn't asked about in the same breath.
            foreach (var record in kept.Where(Wanted))
            {
                if (replaced.RemoveAll(r => r.Id == record.Id) > 0)
                {
                    problems.Add($"{record.Name}: {OptimizeFiles.AskedFor}");
                }
            }

            // In one order every time, so an admin who kept the first ones can be asked about those after them.
            var skip = Math.Clamp(skipReplaced, 0, replaced.Count);
            var asked = replaced.OrderBy(r => r.File, StringComparer.Ordinal).Skip(skip).Take(ReplacedPerQuestion).ToList();
            return new OptimizeDeletedDto(count, bytes, problems, asked, replaced.Count - skip - asked.Count);
        }
    }

    /// <summary>
    /// Holds, to be deleted a day from now, the kept originals of files that were since replaced in the library, which
    /// the admin was asked about by name and agreed to. Nothing is deleted here. Each is held only if the file the
    /// admin was shown is still the one in the library and the file kept aside is the original as it was; never one
    /// whose optimized file is in place, missing or unreadable. A run after the day deletes it if all of that still
    /// holds, and keeps it otherwise; <see cref="KeepHeld"/> takes the agreement back before then.
    /// </summary>
    /// <param name="agreed">What the admin agreed to: each as <see cref="DeleteOriginals(string?, string?, int)"/> named
    /// it.</param>
    /// <returns>How many are held, their bytes, and why any were not.</returns>
    public OptimizeDeletedDto HoldReplaced(IReadOnlyList<OptimizeReplacedDto> agreed)
    {
        lock (OptimizeFiles.Gate)
        {
            if (_activity.Snapshot().Running)
            {
                return new OptimizeDeletedDto(0, 0, ["Stop the optimizer first."]);
            }

            var problems = new List<string>();
            var held = new List<OptimizeRecord>();
            var due = _time.GetUtcNow() + HoldFor;
            foreach (var one in agreed.DistinctBy(a => a.Id))
            {
                if (_journal.Find(one.Id) is not { OriginalKept: true } record)
                {
                    problems.Add($"{one.Name ?? one.Id}: No original is kept for this file any more.");
                    continue;
                }

                if (record.Held && !KeptUnsaved(record))
                {
                    problems.Add($"{record.Name}: Its original is already held to be deleted.");
                    continue;
                }

                var problem = string.IsNullOrEmpty(one.Seen)
                    ? "It wasn't said which file in the library this was agreed for."
                    : OptimizeFiles.ReplacedProblem(record, one.Seen);
                if (problem is not null)
                {
                    problems.Add($"{record.Name}: {problem}");
                    continue;
                }

                held.Add(record with { OriginalDueAt = due, ReplacedSeen = one.Seen });
            }

            // What kept any of these after all until now (a note, or memory) is left as it is until the agreement is
            // on record: were the write to fail, or Jellyfin to stop here, they're kept still.
            if (held.Count > 0 && Record(held) is { } unsaved)
            {
                problems.Add($"Lumen couldn't update its history, so no original is held to be deleted: {unsaved}");
                held.Clear();
            }

            // Agreed to afresh and on record, so an earlier note that it's kept after all no longer stands. One that
            // can't be taken away still does, and a run would keep that original: so the admin is told it stays kept,
            // not "held", and the agreement is taken back on record, for that to hold whatever becomes of the note.
            foreach (var record in held.ToList())
            {
                if (OptimizeFiles.ForgetKept(record))
                {
                    _keptUnsaved.Remove(record.Id);
                    continue;
                }

                held.Remove(record);
                _keptUnsaved.Add(record.Id);
                if (Record([Kept(record, _time.GetUtcNow())]) is null)
                {
                    _keptUnsaved.Remove(record.Id);
                    problems.Add($"{record.Name}: Lumen's note that this original is kept couldn't be removed, so it stays kept: {OptimizeFiles.KeepNote(record)}");
                }
                else
                {
                    problems.Add($"{record.Name}: Lumen's note that this original is kept couldn't be removed, and then its history couldn't be updated. It stays kept while that note is there, and otherwise only until Jellyfin restarts. Press Keep after all once this is fixed: {OptimizeFiles.KeepNote(record)}");
                }
            }

            return new OptimizeDeletedDto(0, 0, problems, Held: held.Count, HeldSize: held.Sum(r => r.SourceSize));
        }
    }

    /// <summary>
    /// Takes back the agreement to delete the originals of replaced files: every original held to be deleted is kept
    /// after all, as if it had never been agreed to. No media file is touched, so it works while the optimizer is
    /// running. When the history can't take it down, a note is left for each original in the library's Lumen folder
    /// instead (<see cref="OptimizeFiles.NoteKept"/>), which the run that would delete it reads first.
    /// </summary>
    /// <returns>Null when they're kept (or none was held), else what to tell the admin.</returns>
    public string? KeepHeld()
    {
        using var asking = new Asking(_asked, null);
        lock (OptimizeFiles.Gate)
        {
            // With no history to read there's none to change, and the agreements in the file are in force again once
            // it reads (after a restart: it's read once): saying "kept" here would be a promise nothing keeps.
            if (!_journal.Usable)
            {
                return "Lumen can't read its optimizer history, so it couldn't take back what's held to be deleted. Check the file lumen/optimize.json in Jellyfin's data folder, restart Jellyfin, then press this again.";
            }

            // Every agreement on record, not only the ones in force: one whose original is out of reach just now (and
            // so isn't counted as kept, or held) must not come back into force when the original does.
            var now = _time.GetUtcNow();
            var agreed = _journal.All().Where(r => r.ReplacedSeen is not null).ToList();
            var ids = agreed.Select(r => r.Id).ToList();
            if (agreed.Count > 0 && Record(agreed.Select(r => Kept(r, now)).ToList()) is { } unsaved)
            {
                _keptUnsaved.UnionWith(ids);

                // Every one is tried, whatever came of the one before it.
                // By the file in the library, as in the question: two versions of a title share its name. The page
                // goes by the history, so it lists them all as held still, and the button is there to press again.
                var unnoted = agreed.Where(r => !OptimizeFiles.NoteKept(r)).Select(r => r.Final).ToList();
                return unnoted.Count == 0
                    ? $"Lumen couldn't update its history, so it left a note for each of those originals in the library's .lumen folder instead: they're kept, though this page lists them as held until the history can be written. Press this again once this is fixed: {unsaved}"
                    : unnoted.Count == agreed.Count
                        ? $"Lumen couldn't update its history, so those originals are kept only until Jellyfin restarts. Try again once this is fixed: {unsaved}"
                        : $"Lumen couldn't update its history, so it left a note in the library's .lumen folder for the originals it could: those are kept. It couldn't leave one for {string.Join(", ", unnoted)}, kept only until Jellyfin restarts. Press this again once this is fixed: {unsaved}";
            }

            _keptUnsaved.ExceptWith(ids);
            foreach (var record in agreed)
            {
                OptimizeFiles.ForgetKept(record);
            }

            return null;
        }
    }

    /// <summary>The encoder for a run: the graphics card only when a test encode on it really works.</summary>
    internal async Task<EncoderChoice> ChooseEncoderAsync(OptimizeSettings settings, CancellationToken cancellationToken)
    {
        if (_host.FfmpegPath is not { } ffmpeg)
        {
            return new EncoderChoice(null, null, "Jellyfin has no FFmpeg to optimize with.");
        }

        var hardware = settings.Encoder == OptimizeSettings.EncoderSoftware
            ? null
            : OptimizeEncoders.Hardware(settings.Codec, _host.HardwareAcceleration, _host.VaapiDevice);
        var works = hardware is not null
            && _host.HasEncoder(hardware.Name)
            && (await _tools.RunAsync(ffmpeg, OptimizeEncoders.ProbeCommand(hardware), null, EncoderTestLimit, cancellationToken).ConfigureAwait(false)).Ok;
        var choice = OptimizeEncoders.Choose(settings.Codec, settings.Encoder, hardware, works, _host.HasEncoder(OptimizeEncoders.Software(settings.Codec).Name));
        if (choice.Encoder?.Name != OptimizeEncoders.X265 && choice.Fallback?.Name != OptimizeEncoders.X265)
        {
            return choice;
        }

        var test = await _tools.RunAsync(ffmpeg, OptimizeEncoders.ProbeCommand(new OptimizeEncoder(OptimizeEncoders.X265), "warning"), null, EncoderTestLimit, cancellationToken).ConfigureAwait(false);
        if (!OptimizeEncoders.LacksPool(test))
        {
            return choice;
        }

        // As many as x265 would have started itself. Jellyfin's own limit on encoding threads is applied file by file.
        return choice with { Encoder = Pooled(choice.Encoder), Fallback = Pooled(choice.Fallback) };

        OptimizeEncoder? Pooled(OptimizeEncoder? encoder) => encoder?.Name == OptimizeEncoders.X265 ? encoder with { Pool = Processors } : encoder;
    }

    private static string? Summary(int optimized, int noSaving, int failed, int noRoom, int passedOver)
    {
        if (optimized + noSaving + failed + noRoom + passedOver == 0)
        {
            return null;
        }

        var parts = new List<string> { optimized == 1 ? "1 file optimized" : $"{optimized} files optimized" };
        if (noSaving > 0)
        {
            parts.Add($"{noSaving} kept as they were (no saving)");
        }

        if (failed > 0)
        {
            parts.Add($"{failed} failed (originals untouched)");
        }

        if (noRoom > 0)
        {
            parts.Add($"{noRoom} waiting for free disk space");
        }

        if (passedOver > 0)
        {
            parts.Add($"{passedOver} left for next time");
        }

        var summary = string.Join(", ", parts) + ".";
        return noRoom > 0 ? summary + " A file needs its own size free on its disk, on top of the 5% (512 MB to 50 GB) Lumen leaves." : summary;
    }

    // Counted from when the file was optimized, so days chosen later cover the originals kept before that too. One held
    // to be deleted goes by its own day, and one kept after all stays until that day is over, as the admin was told.
    private static bool PastDays(OptimizeRecord record, int days, DateTimeOffset now) =>
        record.OriginalKept && !record.Held && !(record.OriginalDueAt > now) && record.At <= now.AddDays(-days);

    // A held original that's kept after all. "Delete after" then leaves it alone as it does after a failed Undo: the
    // agreement's one day took the place of any later one the original had already been promised.
    private static OptimizeRecord Kept(OptimizeRecord record, DateTimeOffset now) =>
        record with { ReplacedSeen = null, OriginalDueAt = OptimizeFiles.SparedUntil(record, now) };

    private static bool Undoable(OptimizeRecord record) =>
        record.State == OptimizeState.Done && (record.Original is null || record.OriginalKept || record.Undoing);

    private static bool Open(OptimizeRecord record) => record.State == OptimizeState.Swapping || record.Undoing;

    // Asked before the original is put back: with the settings as they are, a run would leave the file alone, and the
    // optimized one is deleted by then.
    private static string? RedoProblem(OptimizeRecord record, Dictionary<string, OptimizeRecord> newest, OptimizeSettings settings, Lazy<IReadOnlyList<string>> chosen) => record switch
    {
        { OriginalKept: false } or { Held: true } => "Only a file whose original is still kept can be made again.",
        _ when newest[record.Source].Id != record.Id => "There's a newer result for this file. Reload the page to see it.",
        _ when !settings.Enabled => "Turn the optimizer on and save first.",
        _ when settings.Location != OptimizeSettings.InLibrary => "Optimized files now go to another folder, so this one can't be made again in its place.",
        _ when record.ToCodec != settings.Codec => "The format has been changed since this file was optimized, so it can't be made again.",
        _ when OptimizeRules.Finer(record.Quality) == OptimizeRules.Finer(settings.Quality) => "This file was already made at the quality chosen now.",
        _ when OptimizePaths.Root(record.Source, chosen.Value) is null => "This file's library isn't turned on for the optimizer. Turn it on and save first.",
        _ => null,
    };

    // One that isn't going to be tried again; or is, but only after a wait the admin can end.
    private static bool CanRetry(OptimizeRecord record) =>
        (!record.Retry || record.RetryAfter is not null) && record.State is OptimizeState.Failed or OptimizeState.NoSaving or OptimizeState.Undone;

    /// <summary>The settings as far as they shape a file's optimizing: without the days, with the folder as the plan
    /// reads it (the same folder spelled another way is the same), and with no folder while files aren't sent to one.</summary>
    private static OptimizeSettings Shaping(OptimizeSettings settings) => settings with
    {
        OriginalsDays = 0,
        Folder = settings.Location != OptimizeSettings.InFolder
            ? null
            : OptimizeSettings.FolderProblem(settings.Folder) is null
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Folder!.Trim()))
                : settings.Folder,
    };

    /// <summary>A short stand-in for a set of results: the same for the same results, whatever their order.</summary>
    private static string SetOf(IEnumerable<OptimizeRecord> records)
    {
        var ids = string.Join('\n', records.Select(r => r.Id).Order(StringComparer.Ordinal));
        return ids.Length == 0 ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ids)))[..16];
    }

    // No file is moved under a run. But the admin asked for this original back, and a run is what would delete it: an
    // agreement to is taken back now, as Keep after all can be while one is going.
    private string WhileRunning(OptimizeRecord record) => record is { OriginalDeletedAt: not null, ReplacedSeen: null }
        ? "The original has already been deleted, so there's nothing to put back."
        : $"Stop the optimizer first. {Unhold(record)}".TrimEnd();

    // To be made again or not is on record from the first moment, so an Undo that's cut off and finished later still
    // says it.
    private (bool Found, string? Problem) PutBack(string id, bool again)
    {
        // Before anything that can wait, the history included: a run about to delete this original looks for it.
        using var asking = new Asking(_asked, id);
        lock (OptimizeFiles.Gate)
        {
            if (_journal.Find(id) is not { } record)
            {
                return (false, null);
            }

            if (_activity.Snapshot().Running)
            {
                return (true, WhileRunning(record));
            }

            var now = _time.GetUtcNow();
            if (record.Undoing)
            {
                // Begun before and never finished: carried through from where it stands.
                var settled = OptimizeFiles.RecoverUndo(record with { Retry = again }, now);
                var unsaved = settled == record ? null : Save(settled, settled.State == OptimizeState.Undone ? "The original is back" : "Nothing was changed");
                if (settled.State != OptimizeState.Undone)
                {
                    return (true, unsaved ?? settled.Reason ?? "The original couldn't be moved back.");
                }

                Changed(settled);
                return (true, unsaved);
            }

            // The record as the disk shows it: an original that was out of reach when a run looked is kept after all,
            // and an Undo that was made but never recorded is recorded now.
            var seen = OptimizeFiles.Reconcile(record, now);
            if (record.State == OptimizeState.Done && seen.State == OptimizeState.Undone)
            {
                // Where that can't be written, the history still holds an agreement to delete this original: asking
                // for it back takes that back, as on every other way out of here.
                var unwritten = Save(seen with { Retry = again }, "The original is back");
                return (true, unwritten is not null && record.ReplacedSeen is not null ? $"{unwritten} {Unhold(record)}".TrimEnd() : unwritten);
            }

            // On record before a file moves, like a swap: an Undo that Jellyfin stopping, or a move failing, cut off
            // is then finished at the next run, not left with the title missing and nothing to say why.
            // Asking for the original back also takes back an agreement to delete it, from the moment the Undo is on
            // record: however the Undo ends, the agreement doesn't come back with it.
            // Whether the folder is a drive of its own is looked at afresh while the optimized file shows it's there:
            // what was a drive may since have been made an ordinary folder.
            record = seen with { Drive = seen.Original is not null && File.Exists(seen.Final) ? OptimizeFiles.Drive(seen.Source) : seen.Drive };
            var unheld = record with { ReplacedSeen = null };
            var began = false;
            var outcome = OptimizeFiles.Undo(record, () => began = Save(unheld with { Undoing = true, Retry = again }, "Nothing was changed") is null);
            if (began)
            {
                // The history says the agreement is taken back, so a note saying so has nothing left to do.
                OptimizeFiles.ForgetKept(record);
            }

            if (outcome.Problem is { } problem)
            {
                if (began)
                {
                    // Not deleted for its age either, before the admin has had some days to ask again.
                    Save(outcome.Open ? unheld with { Undoing = true, Retry = again, Reason = problem } : unheld with { OriginalDueAt = OptimizeFiles.SparedUntil(record, now) }, "Nothing was changed");
                }
                else
                {
                    // Refused before anything was put on record. The admin asked for this original back all the same,
                    // which is no less a "don't delete it" than Keep after all. Gone by what's on record, not by how
                    // the disk looks just now: an original only out of reach reads here as no longer agreed for,
                    // while the history still says it is.
                    problem = $"{problem} {Unhold(record)}".TrimEnd();
                }

                return (true, problem);
            }

            Changed(record);
            return (true, Save(record with { State = OptimizeState.Undone, Retry = again, Reason = null, At = now, OriginalDueAt = null, ReplacedSeen = null }, "The original is back"));
        }
    }

    private async Task<string?> RunAsync(OptimizeSettings settings, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!_journal.Usable)
        {
            throw new OptimizeStopException("Lumen can't read its optimizer history, so nothing was optimized.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var keptAfterAll = Settle(cancellationToken);
        if (!settings.Enabled)
        {
            return null;
        }

        // Before anything is cleared up or deleted: which of those apply is what the choice says.
        if (!OptimizeSettings.IsLocation(settings.Location))
        {
            throw new OptimizeStopException($"{OptimizeSettings.UnknownLocation} Nothing was optimized.");
        }

        if (settings.Location == OptimizeSettings.InFolder && OptimizeSettings.FolderProblem(settings.Folder) is { } folderProblem)
        {
            throw new OptimizeStopException(folderProblem);
        }

        Sweep(settings);

        // Only while optimized files replace their originals: with them going to another folder the page offers no
        // days to choose and says nothing is deleted, so days chosen before that don't go on deleting what was kept.
        if (settings.OriginalsDays > 0 && settings.Location == OptimizeSettings.InLibrary)
        {
            var now = _time.GetUtcNow();
            var problems = new List<string>();
            lock (OptimizeFiles.Gate)
            {
                // Not one whose day isn't over, held or since kept after all, nor one this run has just kept after all.
                var due = _journal.All().Where(r => PastDays(r, settings.OriginalsDays, now) && !keptAfterAll.Contains(r.Id)).ToLookup(KeptUnsaved);

                // An Undo asked for these when the history couldn't take that down: they get their days now.
                var asked = due[true].ToList();
                if (asked.Count > 0 && Record(asked.Select(r => Kept(r, now)).ToList()) is null)
                {
                    Forget(asked);
                }

                // Nor any once the days were changed, optimized files sent to another folder, or the optimizer turned
                // off, and that saved: asked before each one, since the ones before it can take a while. Nor any that
                // the history doesn't take a write for just before, as with the held ones: it may not have taken down
                // that an original is to be left alone either, and a restart since then forgot it.
                DeleteOriginals(
                    due[false].ToList(),
                    problems,
                    cancellationToken,
                    still: r => OptimizeSettings.From(_config.Current) is { Enabled: true, Location: OptimizeSettings.InLibrary } saved && saved.OriginalsDays == settings.OriginalsDays && Record([r]) is null);
            }

            foreach (var problem in problems)
            {
                _logger.LogWarning("Lumen optimizer kept an original past its days: {Problem}", problem);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        // After the putting right and the clearing up above, which go by what was done and not by this choice. The
        // page won't save the optimizer turned on with no library; a configuration from elsewhere can say so.
        var chosen = settings.LibraryIds();
        if (chosen.Count == 0)
        {
            throw new OptimizeStopException($"{OptimizeSettings.NoLibraries} Nothing was optimized.");
        }

        var choice = await ChooseEncoderAsync(settings, cancellationToken).ConfigureAwait(false);
        if (choice.Encoder is null)
        {
            throw new OptimizeStopException(choice.Problem ?? "Jellyfin's FFmpeg has no encoder to optimize with.");
        }

        // Only the files in a library the optimizer was given: one in two libraries counts if either was.
        var (scanned, unseen) = await ScanWithReturnedAsync(settings, cancellationToken).ConfigureAwait(false);
        var files = scanned.Where(f => f.LibraryIds.Any(chosen.Contains)).ToList();

        // One an admin put back to be made again comes before all others, the latest first: they're waiting for it.
        // Then the most to save first; but a file an earlier run was cut short on goes after the ones not yet tried, and
        // among those the one left longest goes first, so one that outlasts the night can't hold up the rest every
        // night.
        var cutShort = CutShort();
        var again = Newest().Where(pair => pair.Value is { State: OptimizeState.Undone, Retry: true }).ToDictionary(pair => pair.Key, pair => pair.Value.At, OptimizePaths.Comparer);
        var candidates = OptimizePreview.Candidates(files, settings.Codec, settings.Quality, OptimizePreview.Known(_journal, settings, _time.GetUtcNow()), minSize: MinSize)
            .OrderByDescending(c => c.File.Path is { } path && again.TryGetValue(path, out var putBack) ? putBack : DateTimeOffset.MinValue)
            .ThenBy(c => c.File.Path is { } path && cutShort.TryGetValue(path, out var last) ? last : DateTimeOffset.MinValue)
            .ThenByDescending(c => c.File.Size!.Value - c.Decision.EstimatedSize)
            .Select(c => c.File)
            .ToList();
        _activity.Total(candidates.Count);

        // Lumen's folders this run found it can't write in, with why. The files that go through one wait, and those that
        // go through another (each library folder has its own) are optimized all the same.
        var unwritable = new Dictionary<string, string>(OptimizePaths.Comparer);
        string? Hidden(StorageFile file) => file.Path is null ? null : OptimizePaths.Plan(file.Path, _host.LibraryFolders(), settings, string.Empty)?.Hidden;

        int optimized = 0, noSaving = 0, failed = 0, noRoom = 0, passedOver = 0;
        var ended = Ended(settings);
        for (var i = 0; i < candidates.Count && ended is null; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (unwritable.Count > 0 && Hidden(candidates[i]) is { } closed && unwritable.ContainsKey(closed))
            {
                passedOver++;
                _activity.FileDone();
                progress.Report((i + 1.0) / candidates.Count * 100);
                continue;
            }

            // Playback comes first: no new encode starts while anyone is watching.
            while ((ended ??= Ended(settings)) is null && _host.AnyonePlaying())
            {
                _activity.Paused(true);
                await Task.Delay(PlaybackCheck, _time, cancellationToken).ConfigureAwait(false);
            }

            // Turned off, or set another way, and saved while the run was going: it ends here, before the next file.
            // Once seen it stays seen, here or while a file was in hand: settings put back since don't restart a
            // run that already left a file for them.
            if (ended is not null)
            {
                break;
            }

            var file = candidates[i];
            var at = i;
            _activity.File(file.Name);
            var outcome = await _runner.RunAsync(
                file,
                settings,
                choice,
                percent =>
                {
                    _activity.Progress(percent);
                    progress.Report((at + (percent / 100)) / candidates.Count * 100);
                },
                () => (ended ??= Ended(settings)) is null,
                cancellationToken).ConfigureAwait(false);
            _activity.FileDone();
            progress.Report((i + 1.0) / candidates.Count * 100);
            if (outcome.Unwritable is { } why && Hidden(file) is { } hidden && unwritable.TryAdd(hidden, why))
            {
                _logger.LogWarning("Lumen optimizer left the files that go through one of its folders for next time. {Why}", why);
            }

            switch (outcome.Record?.State)
            {
                case OptimizeState.Done:
                    optimized++;
                    break;
                case OptimizeState.NoSaving:
                    noSaving++;
                    break;
                case OptimizeState.Failed:
                    failed++;
                    break;
                default:
                    // Only counted: on a disk that stays full, a line for each would be thousands every night.
                    if (outcome.NoRoom)
                    {
                        noRoom++;
                        break;
                    }

                    passedOver++;
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation("Lumen optimizer passed over {Name}: {Why}", file.Name, outcome.PassedOver);
                    }

                    break;
            }
        }

        var summary = Summary(optimized, noSaving, failed, noRoom, passedOver);
        if (unwritable.Count > 0)
        {
            summary = $"{summary} Files that need a folder Lumen can't use were left for next time. {string.Join(" ", unwritable.Values)}";
        }

        if (ended is null && unseen.Count > 0)
        {
            var rest = unseen.Count == 1 ? $"the original of {unseen[0]} is back, so it's" : $"{unseen.Count} originals are back, so they're";
            summary = $"{summary} Jellyfin hasn't noticed yet that {rest} left for the next run.".TrimStart();
        }

        return ended is null ? summary : $"{ended} {summary}".TrimEnd();
    }

    /// <summary>
    /// Why a run under way goes no further, or null while it may: the optimizer was turned off, or what it's to do
    /// (the format, the quality, how it's encoded, which data rates it leaves alone, where optimized files go, which libraries it works in) was changed, and that was saved. The run chose its
    /// files, its encoder and its folders by the settings it began with, so it doesn't carry on by them once they're
    /// no longer what the page shows. The days originals are kept don't come into it: they shape no file's optimizing.
    /// </summary>
    private string? Ended(OptimizeSettings settings)
    {
        var saved = OptimizeSettings.From(_config.Current);
        return !saved.Enabled
            ? "The optimizer was turned off, so the run stopped."
            : Shaping(saved) != Shaping(settings)
                ? "The optimizer's settings were changed, so the run stopped. The next run goes by the new ones."
                : null;
    }

    /// <summary>
    /// The library's files, once Jellyfin has seen the originals that were just put back to be tried again: until then
    /// it describes the optimized file that was there, and the run would pass them over.
    /// </summary>
    /// <returns>The files, and the names of any titles Jellyfin still hasn't seen after <see cref="BackWithin"/>.</returns>
    private async Task<(IReadOnlyList<StorageFile> Files, IReadOnlyList<string> Unseen)> ScanWithReturnedAsync(OptimizeSettings settings, CancellationToken cancellationToken)
    {
        var files = await ScanAsync(cancellationToken).ConfigureAwait(false);
        var folders = _host.LibraryFolders(settings.LibraryIds());
        var now = _time.GetUtcNow();
        var started = _time.GetTimestamp();
        var back = Newest().Values
            .Where(r => r is { State: OptimizeState.Undone, Retry: true } && r.At + BackWithin > now && r.ToCodec == settings.Codec && OptimizePaths.Root(r.Source, folders) is not null)
            .ToList();
        bool Seen(OptimizeRecord r) => files.Any(f => f.Size == r.SourceSize && string.Equals(f.VideoCodec, r.FromCodec, StringComparison.OrdinalIgnoreCase) && OptimizePaths.Same(f.Path!, r.Source));

        back.RemoveAll(Seen);
        try
        {
            // By the time gone by as well: a clock that's put back would have it wait for hours.
            var late = false;
            while (back.Count > 0 && !late && Ended(settings) is null)
            {
                _activity.Waiting(back.Count == 1
                    ? $"Waiting for Jellyfin to notice that the original of {back[0].Name} is back"
                    : $"Waiting for Jellyfin to notice that {back.Count} originals are back");
                await Task.Delay(BackCheck, _time, cancellationToken).ConfigureAwait(false);

                // One file is quickly looked up; the whole library is read again only when that has something new, and
                // once more at the end.
                late = _time.GetElapsedTime(started) >= BackWithin || !back.Exists(r => r.At + BackWithin > _time.GetUtcNow());
                if (late || back.Exists(r => _host.SizeOf(r.Source) == r.SourceSize))
                {
                    files = await ScanAsync(cancellationToken).ConfigureAwait(false);
                    back.RemoveAll(Seen);
                }
            }
        }
        finally
        {
            _activity.Waiting(null);
        }

        return (files, back.ConvertAll(r => r.Name));
    }

    private async Task<IReadOnlyList<StorageFile>> ScanAsync(CancellationToken cancellationToken)
    {
        var (status, files) = await _storage.GetScanAsync(true, cancellationToken).ConfigureAwait(false);
        while (status.State == StorageState.Computing)
        {
            await Task.Delay(ScanCheck, _time, cancellationToken).ConfigureAwait(false);
            (status, files) = await _storage.GetScanAsync(false, cancellationToken).ConfigureAwait(false);
        }

        return status.State == StorageState.Ready && files is not null
            ? files
            : throw new OptimizeStopException("Lumen couldn't read the libraries, so nothing was optimized.");
    }

    /// <summary>
    /// Settles every swap a restart interrupted, before anything new is moved, and brings records an unsaved Undo or
    /// delete left behind back in line with the disk. A swap that can't be settled yet (its drive is offline) stays
    /// open, with why, and is no reason to hold up every other file.
    /// </summary>
    /// <returns>The ids of the held originals this run kept after all.</returns>
    private HashSet<string> Settle(CancellationToken cancellationToken)
    {
        lock (OptimizeFiles.Gate)
        {
            var now = _time.GetUtcNow();
            foreach (var record in _journal.All().Where(r => r.State == OptimizeState.Swapping))
            {
                var settled = OptimizeRules.Paced(OptimizeFiles.Recover(record, now), _journal.All());
                if (settled != record && Save(settled, "An interrupted file was put right") is { } problem)
                {
                    throw new OptimizeStopException(problem);
                }

                if (settled.State == OptimizeState.Swapping)
                {
                    _logger.LogWarning("Lumen optimizer: {Name} was interrupted mid-swap and couldn't be put right yet: {Reason}", record.Name, settled.Reason);
                    continue;
                }

                _logger.LogWarning("Lumen optimizer: {Name} was interrupted mid-swap and is now {State}", record.Name, settled.State);
                Changed(settled);
            }

            foreach (var record in _journal.All().Where(r => r.Undoing))
            {
                var settled = OptimizeFiles.RecoverUndo(record, now);
                if (settled != record && Save(settled, "An interrupted Undo was put right") is { } problem)
                {
                    throw new OptimizeStopException(problem);
                }

                if (settled.Undoing)
                {
                    _logger.LogWarning("Lumen optimizer: an Undo of {Name} was interrupted and couldn't be finished yet: {Reason}", record.Name, settled.Reason);
                    continue;
                }

                _logger.LogWarning("Lumen optimizer: an Undo of {Name} was interrupted and is now {State}", record.Name, settled.State);
                Changed(settled);
            }

            // By the time this began, not the time it is now: putting a file right can take minutes under the gate,
            // and a "keep after all" pressed in those minutes waits for it. An original whose day ran out meanwhile
            // goes at the next run, if it's still held then.
            Reconcile();
            return FinishHeld(cancellationToken, now);
        }
    }

    /// <summary>
    /// Deals with the originals held to be deleted. One whose library file is no longer the file the admin agreed for
    /// (gone, changed again, unreadable), or that is no longer the original as it was, is kept after all, whenever
    /// that's seen. One whose day has passed with everything as it was is deleted. Done whether or not the optimizer
    /// is turned on: the admin agreed to these, as with any other delete.
    /// </summary>
    /// <param name="cancellationToken">Stops before the first and between two: a run that was stopped deletes no more.</param>
    /// <param name="asOf">The time a held original's day is measured to; now, when not given.</param>
    /// <returns>The ids of the ones kept after all.</returns>
    private HashSet<string> FinishHeld(CancellationToken cancellationToken, DateTimeOffset? asOf = null)
    {
        lock (OptimizeFiles.Gate)
        {
            var now = asOf ?? _time.GetUtcNow();
            var deleted = new List<OptimizeRecord>();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var record in _journal.All().Where(r => r.Held))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (KeptUnsaved(record))
                    {
                        // Kept after all already, by a write that failed: written now, and not acted on.
                        _logger.LogWarning("Lumen optimizer kept the original of {Name}: it was kept after all, which only a note or memory had taken down (a note that can't be looked for counts)", record.Name);
                        KeepAfterAll(record);
                        kept.Add(record.Id);
                        continue;
                    }

                    // A history that can't be written may not have taken down that this one is kept after all either,
                    // and a restart since then forgot it. So none is deleted unless the history has just taken a
                    // write: this record, as it is, before each one. One that isn't deleted is still looked at, so
                    // that a file gone from the library ends the agreement whether or not the history can say so.
                    var delete = now >= record.OriginalDueAt && Record([record]) is null;
                    var problem = delete
                        ? OptimizeFiles.DeleteOriginal(record, record.ReplacedSeen, Wanted)
                        : OptimizeFiles.ReplacedProblem(record, record.ReplacedSeen!);
                    if (problem is not null)
                    {
                        // Written at once, also when a press for it is waiting, which would do the same: Jellyfin may
                        // stop before the rest are dealt with, or before the press gets to it.
                        _logger.LogWarning("Lumen optimizer kept the original of {Name} after all: {Problem}", record.Name, problem);
                        KeepAfterAll(record);
                        kept.Add(record.Id);
                    }
                    else if (delete)
                    {
                        deleted.Add(record with { OriginalDeletedAt = _time.GetUtcNow(), OriginalDueAt = null, ReplacedSeen = null, Reason = null });
                    }
                }
            }
            finally
            {
                // One write for the lot. Should it fail, the next run sees the originals gone and corrects the records.
                if (deleted.Count > 0)
                {
                    SaveAll(deleted);
                }
            }

            return kept;
        }
    }

    /// <summary>Brings finished jobs' records back in line with the disk. Changes no file.</summary>
    private void Reconcile()
    {
        lock (OptimizeFiles.Gate)
        {
            var now = _time.GetUtcNow();
            var stale = _journal.All()
                .Where(r => r.State == OptimizeState.Done && r.Original is not null)
                .Select(r => (Was: r, Is: OptimizeFiles.Reconcile(r, now)))
                .Where(pair => pair.Is != pair.Was)
                .Select(pair => pair.Is)
                .ToList();
            if (stale.Count > 0 && SaveAll(stale) is null)
            {
                // No agreement is left on these records, so neither is a note that one was taken back.
                foreach (var record in stale.Where(r => r.ReplacedSeen is null))
                {
                    OptimizeFiles.ForgetKept(record);
                }
            }
        }
    }

    /// <summary>Clears work files that interrupted runs left behind, in every folder Lumen keeps them in.</summary>
    private void Sweep(OptimizeSettings settings)
    {
        // An open Undo's set-aside optimized file is kept like an open swap's work file: recovery may want it back.
        var open = _journal.All()
            .Where(Open)
            .Select(r => r.Undoing ? OptimizeFiles.UndoAside(r) : r.Work)
            .ToHashSet(OptimizePaths.Comparer);
        var hidden = _host.LibraryFolders()
            .Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r))
            .Select(r => Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)), OptimizePaths.HiddenFolder));
        if (settings.Location == OptimizeSettings.InFolder && !string.IsNullOrWhiteSpace(settings.Folder))
        {
            hidden = hidden.Append(Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Folder)), OptimizePaths.HiddenFolder));
        }

        lock (OptimizeFiles.Gate)
        {
            var gone = hidden.Sum(folder => OptimizeFiles.Sweep(folder, open));
            if (gone > 0 && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Lumen optimizer cleared {Count} leftover work files", gone);
            }
        }
    }

    /// <summary>The files whose newest record says a run was cut short on them, with when.</summary>
    private Dictionary<string, DateTimeOffset> CutShort() => Newest()
        .Where(pair => pair.Value is { State: OptimizeState.Failed, Retry: true })
        .ToDictionary(pair => pair.Key, pair => pair.Value.At, OptimizePaths.Comparer);

    /// <summary>The files among these with nothing in their place (failed, not smaller, undone) that have left the
    /// library since, or that another file has replaced, by the last scan: the disks aren't asked, since one that
    /// doesn't answer would hold up the page. A scan from before the result says nothing, and neither does one from
    /// soon after a file was moved back: Jellyfin may not have seen it return yet.</summary>
    private HashSet<string> Gone(IEnumerable<OptimizeRecord> newest)
    {
        if (_storage.LastScan() is not { } scan)
        {
            return [];
        }

        var untouched = newest
            .Where(r => r.State is OptimizeState.Failed or OptimizeState.NoSaving or OptimizeState.Undone)
            .Where(r => r.At + (r.State == OptimizeState.Undone || r.SourcePrint is not null ? SeenAgainWithin : TimeSpan.Zero) < scan.At)
            .ToList();
        if (untouched.Count == 0)
        {
            return [];
        }

        // Read once for each scan: the page asks every few seconds during a run, and a library can hold a great many files.
        var sizes = _sizes;
        if (sizes is null || !ReferenceEquals(sizes.Files, scan.Files))
        {
            _sizes = sizes = new ScannedSizes(scan.Files);
        }

        return untouched.Where(r => !sizes.Has(r.Source, r.SourceSize)).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The newest record for each file, which is the one history goes by.</summary>
    private Dictionary<string, OptimizeRecord> Newest(IReadOnlyList<OptimizeRecord>? records = null)
    {
        var newest = new Dictionary<string, OptimizeRecord>(OptimizePaths.Comparer);
        foreach (var record in records ?? _journal.All())
        {
            newest[record.Source] = record;
        }

        return newest;
    }

    /// <summary>Deletes the originals of these records, saving them all in one write at the end. Held under the gate
    /// by the caller.</summary>
    /// <param name="records">The records.</param>
    /// <param name="problems">Gets why any original was kept.</param>
    /// <param name="cancellationToken">Stops between two files.</param>
    /// <param name="replaced">Gets the originals kept only because their file was since replaced in the library, for
    /// the admin to be asked about, in place of a problem. A run deleting by age passes none: it never asks, so it
    /// never deletes those.</param>
    /// <param name="still">Asked of each one, just before, whether deleting it is still wanted; none goes once it says
    /// no.</param>
    private (int Count, long Bytes) DeleteOriginals(IReadOnlyList<OptimizeRecord> records, List<string> problems, CancellationToken cancellationToken, List<OptimizeReplacedDto>? replaced = null, Func<OptimizeRecord, bool>? still = null)
    {
        var deleted = new List<OptimizeRecord>();
        long bytes = 0;
        try
        {
            foreach (var record in records)
            {
                if (cancellationToken.IsCancellationRequested || still?.Invoke(record) == false)
                {
                    break;
                }

                if (OptimizeFiles.DeleteOriginal(record, wanted: Wanted) is { } problem)
                {
                    // Asked about only when agreeing would delete it: the original itself is as it was.
                    if (replaced is not null && OptimizeFiles.ReplacedBy(record) is { } seen && OptimizeFiles.KeepsOriginal(record))
                    {
                        replaced.Add(new OptimizeReplacedDto(record.Id, record.Name, record.SourceSize, seen, record.Final));
                    }
                    else
                    {
                        problems.Add($"{record.Name}: {problem}");
                    }

                    if (problem == OptimizeFiles.AskedFor)
                    {
                        // On record before the rest are dealt with: the press that's waiting may never be carried out.
                        KeepAfterAll(record);
                    }

                    continue;
                }

                bytes += record.SourceSize;
                deleted.Add(record with { OriginalDeletedAt = _time.GetUtcNow(), Reason = null });
            }
        }
        finally
        {
            // One write for the lot. Should it fail, the next run sees the originals gone and corrects the records.
            if (deleted.Count > 0 && SaveAll(deleted) is { } unsaved)
            {
                problems.Add(unsaved);
            }
            else
            {
                Forget(deleted);
            }
        }

        return (deleted.Count, bytes);
    }

    /// <summary>
    /// Keeps an original an Undo asked for and couldn't put back: an agreement to delete it is taken back, as
    /// <see cref="KeepHeld"/> does for them all, and "delete after" leaves it alone for some days. Held under the gate
    /// by the caller.
    /// </summary>
    /// <returns>What to tell the admin became of it; nothing when there's nothing to add.</returns>
    private string Unhold(OptimizeRecord record)
    {
        // The record as it's on file, with only that changed: nothing else the caller has worked out is written.
        var onRecord = _journal.Find(record.Id) ?? record;
        if (onRecord.State != OptimizeState.Done || onRecord.Original is null || onRecord is { OriginalDeletedAt: not null, ReplacedSeen: null })
        {
            // Nothing is kept. One that only looked gone, with an agreement still on record, has that taken back.
            return string.Empty;
        }

        var (unsaved, noted) = KeepAfterAll(onRecord);
        if (unsaved is null)
        {
            // Left alone for now already: by an earlier press, or by a run that met this one while it was deleting.
            return onRecord.Held ? "It's no longer held to be deleted."
                : onRecord.OriginalDueAt > _time.GetUtcNow() ? "Lumen won't delete it by itself for now."
                : string.Empty;
        }

        if (onRecord.ReplacedSeen is null)
        {
            // Nothing to press Keep after all for: only its age could have it deleted.
            return noted
                ? $"Lumen couldn't update its history either, so it left a note in the library's .lumen folder instead that “Delete after” is to leave this original alone for now: {unsaved}"
                : $"Lumen couldn't update its history either, so “Delete after” may delete this original once Jellyfin has restarted: {unsaved}";
        }

        return noted
            ? $"Lumen couldn't update its history, so it left a note in the library's .lumen folder instead that this original is kept after all. Press Keep after all once this is fixed: {unsaved}"
            : $"Lumen couldn't update its history, so this original is kept after all only until Jellyfin restarts. Press Keep after all once this is fixed: {unsaved}";
    }

    /// <summary>Puts on record that an original is kept after all, for some days counted from now. Where the history
    /// can't be written it's remembered while Jellyfin runs, noted beside the original for after a restart, and written
    /// at a later run.</summary>
    /// <returns>Why the history couldn't be written, null when it was; and then whether a note was left.</returns>
    private (string? Unsaved, bool Noted) KeepAfterAll(OptimizeRecord record)
    {
        // Remembered first, and forgotten only once written: however the write fails.
        _keptUnsaved.Add(record.Id);
        var written = false;
        var noted = false;
        string? unsaved;
        try
        {
            unsaved = Record([Kept(record, _time.GetUtcNow())]);
            written = unsaved is null;
        }
        finally
        {
            if (written)
            {
                Forget([record]);
            }
            else
            {
                noted = OptimizeFiles.NoteKept(record);
                if (!noted)
                {
                    _logger.LogWarning("Lumen optimizer could neither write to its history nor leave a note that the original of {Name} is kept after all: it is kept only until Jellyfin restarts", record.Name);
                }
            }
        }

        return (unsaved, noted);
    }

    // The history says now what memory or a note did, or there's no original left to say it of.
    private void Forget(IEnumerable<OptimizeRecord> records)
    {
        foreach (var record in records)
        {
            _keptUnsaved.Remove(record.Id);
            if (!OptimizeFiles.ForgetKept(record) && File.Exists(record.Original))
            {
                // Taken as a fresh "keep" each time it's met: to be safe, but it shouldn't go on unexplained.
                _logger.LogWarning("Lumen optimizer couldn't remove its note at {Note}. “Delete after” leaves the original of {Name} alone while that note is there", OptimizeFiles.KeepNote(record), record.Name);
            }
        }
    }

    // Kept after all by a write to the history that failed: remembered while Jellyfin runs, and noted beside the
    // original for after a restart.
    private bool KeptUnsaved(OptimizeRecord record) => _keptUnsaved.Contains(record.Id) || OptimizeFiles.KeptByNote(record);

    /// <summary>Writes records that say what is to be done, no file having changed; null when written, else why not.</summary>
    private string? Record(IReadOnlyList<OptimizeRecord> records)
    {
        try
        {
            _journal.SaveAll(records);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Lumen couldn't write its optimizer history: {Message}", e.Message);
            return e.Message;
        }
    }

    private string? SaveAll(IReadOnlyList<OptimizeRecord> records)
    {
        try
        {
            _journal.SaveAll(records);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Lumen couldn't write its optimizer history: {Message}", e.Message);
            return $"The files were changed, but Lumen couldn't update its history: {e.Message}";
        }
    }

    /// <summary>Writes a record; null when it's written, else what to tell the admin.</summary>
    private string? Save(OptimizeRecord record, string done)
    {
        try
        {
            _journal.Save(record);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Lumen couldn't write its optimizer history for {Name}: {Message}", record.Name, e.Message);
            return $"{done}, but Lumen couldn't update its history: {e.Message}";
        }
    }

    private void Changed(OptimizeRecord record)
    {
        try
        {
            _host.FileChanged(record.Source);
            if (!string.Equals(record.Final, record.Source, StringComparison.Ordinal))
            {
                _host.FileChanged(record.Final);
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning("Lumen couldn't tell Jellyfin that {Path} changed: {Message}", record.Source, e.Message);
        }
    }

    // Whether a press that keeps this original is waiting. Asked with the gate held, so none is halfway through.
    private bool Wanted(OptimizeRecord record) => _asked.Keys.Any(press => press.Id is null ? record.Held : press.Id == record.Id);

    /// <summary>One press that keeps an original, from before it waits for the gate until its answer is ready. Each is
    /// its own, so the same button pressed twice still counts once the first has been answered.</summary>
    private sealed class Asking : IDisposable
    {
        private readonly ConcurrentDictionary<Asking, bool> _asked;

        public Asking(ConcurrentDictionary<Asking, bool> asked, string? id)
        {
            _asked = asked;
            Id = id;
            asked[this] = true;
        }

        /// <summary>Gets the result whose original it's for; null for every held one.</summary>
        public string? Id { get; }

        public void Dispose() => _asked.TryRemove(this, out _);
    }

    /// <summary>The files one scan found, by path, with their sizes.</summary>
    private sealed class ScannedSizes
    {
        private readonly Dictionary<string, long?> _sizes = new(OptimizePaths.Comparer);

        public ScannedSizes(IReadOnlyList<StorageFile> files)
        {
            Files = files;
            foreach (var file in files)
            {
                // One path read twice with two sizes says no more than that it's there.
                if (file.Path is not null && !_sizes.TryAdd(file.Path, file.Size) && _sizes[file.Path] != file.Size)
                {
                    _sizes[file.Path] = null;
                }
            }
        }

        /// <summary>Gets the scan's own list, which stands for the scan.</summary>
        public IReadOnlyList<StorageFile> Files { get; }

        /// <summary>Whether the file is there at this size, or at one Jellyfin doesn't know.</summary>
        public bool Has(string path, long size) => _sizes.TryGetValue(path, out var found) && (found is null || found == size);
    }
}
