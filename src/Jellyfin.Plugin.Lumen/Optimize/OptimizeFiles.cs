namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>A file's size and when it was last written: enough to tell it's still the file that was read.</summary>
/// <param name="Size">Bytes.</param>
/// <param name="ModifiedUtc">Its last write time.</param>
public readonly record struct FileStamp(long Size, DateTime ModifiedUtc)
{
    /// <summary>The file's stamp, or null when it's missing or can't be read.</summary>
    public static FileStamp? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>What became of a verified new file.</summary>
/// <param name="Placed">Whether it's now at its final path (and the original, if it was to be replaced, moved aside).</param>
/// <param name="Verdict">How its size stood against the original's, as read from disk just before.</param>
/// <param name="OriginalSize">The original's bytes on disk; null when they couldn't be read.</param>
/// <param name="OptimizedSize">The new file's bytes on disk; null when they couldn't be read.</param>
/// <param name="Problem">Why it wasn't placed although it was smaller; null otherwise.</param>
/// <param name="Stranded">Whether the original was moved aside and couldn't be put back: the job stays open (and its work
/// file kept) until recovery has the original in the library again.</param>
public sealed record PlaceResult(bool Placed, SizeVerdict Verdict, long? OriginalSize, long? OptimizedSize, string? Problem, bool Stranded = false);

/// <summary>
/// The only code that moves or deletes media files. Each step is a rename or a delete of one whole file, and the rule
/// throughout is that an original is never out of reach: it's either where the library has it or where the journal says
/// it was moved to, until an admin (or the retention they chose) deletes it. A file is only ever taken for the original
/// or for the optimized file when it has the size the journal recorded for it. After Optimisarr's
/// <c>ReplacementService</c> (GPL-3.0; see LICENSES/optimisarr.txt): the original is moved aside first, then the new
/// file moved in, and put back if that fails.
/// </summary>
public static class OptimizeFiles
{
    /// <summary>The file Jellyfin reads as "don't scan this folder".</summary>
    public const string IgnoreFile = ".ignore";

    /// <summary>
    /// Gets the one lock every change to a media file is made under, held from reading a job's record, through its
    /// moves, to saving the record again: a run's swap, an Undo and a delete can't then interleave.
    /// </summary>
    public static Lock Gate { get; } = new();

    /// <summary>Gets the seam tests use to make one move fail, or fail after it has happened, as a dropped share
    /// does. Never set outside tests.</summary>
    internal static AsyncLocal<Action<string, string>?> MoveForTests { get; } = new();

    /// <summary>A file's bytes as the disk has them now; null when it's missing, empty or can't be read.</summary>
    public static long? ActualSize(string path) => FileStamp.Of(path) is { Size: > 0 } stamp ? stamp.Size : null;

    /// <summary>
    /// The first folder between Lumen's own and a file in it that is a link to somewhere else, or null when none is.
    /// Lumen deletes leftovers in its work folder and moves originals into its originals folder: through a link (one
    /// anything able to write to the library could plant) that would be deleting and writing in some other folder.
    /// </summary>
    /// <param name="hidden">Lumen's folder.</param>
    /// <param name="path">A file under it.</param>
    public static string? Link(string hidden, string path)
    {
        var folders = new List<string>();
        for (var folder = Path.GetDirectoryName(path); folder is not null && OptimizePaths.Under(folder, hidden); folder = Path.GetDirectoryName(folder))
        {
            folders.Add(folder);
        }

        folders.Add(hidden);
        return folders.FirstOrDefault(IsLink);
    }

    /// <summary>
    /// Whether a file is the start of another and no more: what a copy that was cut off leaves behind. It's how Lumen
    /// tells its own leftover from a file something else put at the same path, which is never Lumen's to delete. Shorter
    /// than the whole file, with the same bytes at its start and at its end as the whole file has there (an empty file
    /// counts: there is nothing in it to lose). False when either can't be read.
    /// </summary>
    /// <param name="part">The file that may be a leftover.</param>
    /// <param name="whole">The file it would be a copy of.</param>
    /// <param name="orAll">Whether a copy that got to the end counts too: a move can copy a whole file and then fail
    /// to take the first one away.</param>
    public static bool IsPartOf(string part, string whole, bool orAll = false)
    {
        const int Sample = 64 * 1024;
        try
        {
            using var partial = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var full = new FileStream(whole, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (partial.Length > full.Length || (partial.Length == full.Length && !orAll))
            {
                return false;
            }

            var length = (int)Math.Min(Sample, partial.Length);
            return Same(partial, full, 0, length) && Same(partial, full, partial.Length - length, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        static bool Same(FileStream a, FileStream b, long at, int length)
        {
            var one = new byte[length];
            var other = new byte[length];
            a.Position = at;
            b.Position = at;
            a.ReadExactly(one);
            b.ReadExactly(other);
            return one.AsSpan().SequenceEqual(other);
        }
    }

    /// <summary>Makes Lumen's folder and marks it so Jellyfin leaves what's in it out of the library.</summary>
    public static void Hide(string hidden)
    {
        Directory.CreateDirectory(hidden);
        var ignore = Path.Combine(hidden, IgnoreFile);
        if (!File.Exists(ignore))
        {
            File.WriteAllBytes(ignore, []);
        }
    }

    /// <summary>Deletes a job's work file, if it's there. Never throws: a leftover is cleared by <see cref="Sweep"/>
    /// at the start of a later run.</summary>
    public static void Discard(string work)
    {
        try
        {
            File.Delete(work);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next run's sweep.
        }
    }

    /// <summary>
    /// Has the disk take a file's bytes now. A file checked while part of it was only in memory could come back
    /// shorter after a power cut, once it has taken the original's place.
    /// </summary>
    /// <returns>Whether it's on the disk.</returns>
    public static bool Flush(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            RandomAccess.FlushToDisk(handle);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Clears what an interrupted run or Undo left in a work folder. Nothing in there is anyone's only copy of
    /// anything, except the work files of jobs still open, which are kept.
    /// </summary>
    /// <param name="hidden">Lumen's folder.</param>
    /// <param name="keep">The work files of jobs that aren't settled.</param>
    /// <returns>How many files went.</returns>
    public static int Sweep(string hidden, IReadOnlySet<string> keep)
    {
        var gone = 0;
        try
        {
            var work = Path.Combine(hidden, "work");
            if (!Directory.Exists(work) || IsLink(hidden) || IsLink(work))
            {
                return 0;
            }

            foreach (var file in Directory.EnumerateFiles(work))
            {
                if (!keep.Contains(file))
                {
                    File.Delete(file);
                    gone++;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next run.
        }

        return gone;
    }

    /// <summary>
    /// Puts a verified new file where it belongs, if and only if it's smaller than the original. The two sizes are read
    /// from disk here, at the last moment, whatever was measured earlier: equal, larger or unreadable, and the new file
    /// is discarded with the original exactly where it was. The original is also left alone when it has changed since it
    /// was read, when the new file isn't the size that was verified, or when something is already in the way. The
    /// caller records the job in the journal before calling this.
    /// </summary>
    /// <param name="plan">The job's paths.</param>
    /// <param name="read">The original's stamp when the encode started.</param>
    /// <param name="verified">The new file's bytes when it passed its checks.</param>
    public static PlaceResult Place(OptimizePlan plan, FileStamp read, long verified)
    {
        var originalSize = ActualSize(plan.Source);
        var optimizedSize = ActualSize(plan.Work);
        var verdict = OptimizeVerifier.CompareSizes(originalSize, optimizedSize);
        if (verdict != SizeVerdict.Smaller)
        {
            Discard(plan.Work);
            return new PlaceResult(false, verdict, originalSize, optimizedSize, null);
        }

        PlaceResult Refuse(string problem)
        {
            Discard(plan.Work);
            return new PlaceResult(false, verdict, originalSize, optimizedSize, problem);
        }

        if (optimizedSize != verified)
        {
            return Refuse("The new file changed after it was checked, so it wasn't used.");
        }

        if (FileStamp.Of(plan.Source) != read)
        {
            return Refuse("The file changed while it was being optimized, so it was left as it is.");
        }

        var replacing = plan.Original is not null;
        if (File.Exists(plan.Final) && !(replacing && OptimizePaths.Same(plan.Final, plan.Source)))
        {
            return Refuse($"There's already a file at {plan.Final}, so nothing was put there.");
        }

        if (replacing && File.Exists(plan.Original))
        {
            return Refuse($"An earlier original of this file is still kept at {plan.Original}. Delete it or put it back first.");
        }

        if ((Link(plan.Hidden, plan.Work) ?? (replacing ? Link(plan.Hidden, plan.Original!) : null)) is { } link)
        {
            return Refuse($"{link} is a link to another folder, so Lumen didn't move anything through it.");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.Final)!);
            if (!replacing)
            {
                Move(plan.Work, plan.Final);
                return new PlaceResult(true, verdict, originalSize, optimizedSize, null);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(plan.Original!)!);
            Move(plan.Source, plan.Original!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Where a move is a copy (across disks) it can leave part of one behind. Only that is cleared: a file that
            // isn't the start of the one being moved got there some other way (in the moment since the checks above)
            // and isn't Lumen's.
            if (!replacing)
            {
                if (IsPartOf(plan.Final, plan.Work))
                {
                    Discard(plan.Final);
                }

                return Refuse($"Jellyfin couldn't move the files: {e.Message}");
            }

            if (ActualSize(plan.Source) == originalSize)
            {
                // Nothing has moved: the original is whole where it was. A copy of it set aside, cut off or complete,
                // is this move's own and would only stand in the way of the next try.
                if (IsPartOf(plan.Original!, plan.Source, orAll: true))
                {
                    Discard(plan.Original!);
                }

                return Refuse($"Jellyfin couldn't move the files: {e.Message}");
            }

            // The original is no longer whole where the library has it: a share can report an error for a move that
            // went through, or drop part-way. Nothing more is touched; the job stays open, work file kept, and recovery
            // settles it from wherever the original turns out to be.
            return new PlaceResult(
                false,
                verdict,
                originalSize,
                optimizedSize,
                $"Moving the original aside failed part-way ({e.Message}). It's at {plan.Source} or {plan.Original}, and is put right at the next run.",
                true);
        }

        try
        {
            Move(plan.Work, plan.Final);
            return new PlaceResult(true, verdict, originalSize, optimizedSize, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The new file didn't get there: the original goes straight back.
            try
            {
                Move(plan.Original!, plan.Source);
            }
            catch (Exception back) when (back is IOException or UnauthorizedAccessException)
            {
                // Neither move worked (a share that dropped, a disk gone read-only). The work file is kept and the
                // job left open, so recovery puts the original back from where the journal says it is.
                return new PlaceResult(
                    false,
                    verdict,
                    originalSize,
                    optimizedSize,
                    $"The optimized file couldn't be moved into the library ({e.Message}) and the original couldn't be put back ({back.Message}). The original is safe at {plan.Original} and is put back at the next run.",
                    true);
            }

            return Refuse($"The optimized file couldn't be moved into the library, so the original was put back: {e.Message}");
        }
    }

    /// <summary>
    /// Puts a job's original back, taking the optimized file away. Only for a finished job, only when the optimized
    /// file is still the one Lumen wrote (by size): a file someone has since replaced isn't Lumen's to remove; and only
    /// when the file that would be left is whole: the kept original at the size it had, or, for a copy in another
    /// folder, the library's own file still there at that size.
    /// </summary>
    /// <returns>Null when it's undone; otherwise why not, with nothing changed.</returns>
    public static string? Undo(OptimizeRecord record)
    {
        if (record.State != OptimizeState.Done)
        {
            return "Only a finished optimization can be undone.";
        }

        try
        {
            var there = File.Exists(record.Final);
            if (there && ActualSize(record.Final) != record.OptimizedSize)
            {
                return "The optimized file has changed since Lumen wrote it, so nothing was touched.";
            }

            if (record.Original is null)
            {
                // Optimized into another folder: the library was never changed, so only the copy goes, and only while
                // the library still has its own file. With that gone, the copy is the only one there is.
                if (ActualSize(record.Source) != record.SourceSize)
                {
                    return $"The library's own file is no longer at {record.Source}, so the optimized copy is the only one left and was kept.";
                }

                File.Delete(record.Final);
                return null;
            }

            if (Linked(record) is { } link)
            {
                return $"{link} is a link to another folder, so Lumen didn't move anything through it.";
            }

            if (record.OriginalDeletedAt is not null || !File.Exists(record.Original))
            {
                return "The original is no longer kept, so there's nothing to put back.";
            }

            if (ActualSize(record.Original) != record.SourceSize)
            {
                return $"The kept original at {record.Original} isn't the size it was, so nothing was touched.";
            }

            if (!OptimizePaths.Same(record.Final, record.Source) && File.Exists(record.Source))
            {
                return $"There's a file at {record.Source} again, so the original wasn't put back over it.";
            }

            // The optimized file steps aside first, so the original's path is free; it's deleted only once the original
            // is back, and returned if the original can't be moved. Never onto another file: whatever is already at
            // the aside path isn't known to be disposable.
            var aside = Path.Combine(Path.GetDirectoryName(record.Work)!, "undo-" + Path.GetFileName(record.Work));
            if (there)
            {
                if (File.Exists(aside))
                {
                    return $"An earlier Undo left a file at {aside}. Remove it and try again.";
                }

                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                Move(record.Final, aside);
            }

            try
            {
                Move(record.Original, record.Source);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (there)
                {
                    Move(aside, record.Final);
                }

                return $"The original couldn't be moved back: {e.Message}";
            }

            Discard(aside);
            Prune(Path.GetDirectoryName(record.Original)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Jellyfin couldn't move the files: {e.Message}";
        }
    }

    /// <summary>
    /// Deletes a job's kept original, freeing its space. Only while the optimized file that replaced it is still in the
    /// library, unchanged and smaller: if that can't be shown, the original is the only good copy and stays.
    /// </summary>
    /// <returns>Null when it's deleted; otherwise why not, with nothing changed.</returns>
    public static string? DeleteOriginal(OptimizeRecord record)
    {
        if (!record.OriginalKept)
        {
            return "No original is kept for this file.";
        }

        try
        {
            if (Linked(record) is { } link)
            {
                return $"{link} is a link to another folder, so Lumen didn't delete anything through it.";
            }

            var optimized = ActualSize(record.Final);
            var kept = ActualSize(record.Original!);
            if (optimized != record.OptimizedSize || OptimizeVerifier.CompareSizes(kept, optimized) != SizeVerdict.Smaller)
            {
                return "The optimized file is missing, changed or no smaller, so its original was kept.";
            }

            // As for Undo: a file that isn't the size the original had isn't known to be it, and isn't Lumen's to delete.
            if (kept != record.SourceSize)
            {
                return $"The file kept at {record.Original} isn't the size the original was, so it was left alone.";
            }

            File.Delete(record.Original!);
            Prune(Path.GetDirectoryName(record.Original!)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Jellyfin couldn't delete the original: {e.Message}";
        }
    }

    /// <summary>
    /// Settles a swap that was interrupted (Jellyfin stopped, the power went, a move failed both ways), from what's on
    /// disk. A file counts as the original only at the size recorded for it, and as the finished optimized file only at
    /// the size that was verified, so a file cut short by a power cut, part of a copy, or someone else's file is never
    /// taken for either. Whatever can't be told for certain is left exactly as it is and the job stays open.
    /// </summary>
    /// <returns>The record as it now stands: Done; Failed, with the original in the library; or still Swapping, with
    /// why in its reason.</returns>
    public static OptimizeRecord Recover(OptimizeRecord record, DateTimeOffset now)
    {
        if (record.State != OptimizeState.Swapping)
        {
            return record;
        }

        try
        {
            if (Linked(record) is { } link)
            {
                return record with { Reason = $"{link} is a link to another folder, so Lumen didn't move anything through it. Make it a real folder again and this file is put right at the next run." };
            }

            return record.Original is null ? RecoverCopy(record, now) : RecoverSwap(record, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still Swapping: tried again the next time, and nothing is optimized until then.
            return record with { Reason = $"Lumen couldn't finish putting this file right: {e.Message}" };
        }
    }

    /// <summary>
    /// Brings a finished job's record back in line with the disk, for when an Undo or a delete changed the files and
    /// the record couldn't then be saved. Changes no file.
    /// </summary>
    /// <returns>The record as the disk shows it; the same record when it's already right or can't be told.</returns>
    public static OptimizeRecord Reconcile(OptimizeRecord record, DateTimeOffset now)
    {
        if (record.State != OptimizeState.Done || record.Original is null)
        {
            return record;
        }

        // What's seen through a folder that has become a link says nothing about the files this job left.
        if (Linked(record) is not null)
        {
            return record;
        }

        if (record.OriginalDeletedAt is not null)
        {
            // On record as deleted, yet there at the size it had: it was only out of reach (its disk offline for a
            // moment) when the record was made. It's kept after all, and Undo works again; all the more needed if the
            // optimized file has gone meanwhile.
            return ActualSize(record.Original) == record.SourceSize ? record with { OriginalDeletedAt = null } : record;
        }

        // Lumen's folder itself out of reach says nothing about what's in it.
        if (File.Exists(record.Original) || !Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)))
        {
            return record;
        }

        // The original isn't aside any more. Back in the library, at its size: an Undo. Gone, with the optimized file
        // in place: a delete. Anything else (a drive that's offline) says nothing.
        if (ActualSize(record.Source) == record.SourceSize && (OptimizePaths.Same(record.Final, record.Source) || !File.Exists(record.Final)))
        {
            return record with { State = OptimizeState.Undone, At = now };
        }

        return ActualSize(record.Final) == record.OptimizedSize ? record with { OriginalDeletedAt = now } : record;
    }

    private static OptimizeRecord RecoverCopy(OptimizeRecord record, DateTimeOffset now)
    {
        // Into another folder: one move, and the library was never touched.
        var final = ActualSize(record.Final);
        if (record.OptimizedSize > 0 && final == record.OptimizedSize)
        {
            Discard(record.Work);
            return record with { State = OptimizeState.Done, Reason = null, At = now };
        }

        // A file there that is the start of the work file is what Lumen's own copy left when it was cut off. Anything
        // else there isn't Lumen's, and stays.
        if (IsPartOf(record.Final, record.Work))
        {
            File.Delete(record.Final);
        }

        return Fail(record, now, "Jellyfin stopped while this file was being optimized. The library's file was never touched.");
    }

    private static OptimizeRecord RecoverSwap(OptimizeRecord record, DateTimeOffset now)
    {
        OptimizeRecord Open(string why) => record with { Reason = why };

        if (ActualSize(record.Original!) != record.SourceSize)
        {
            // The original was never moved aside (what's at that path, if anything, is an earlier one): it must still
            // be in the library.
            return ActualSize(record.Source) == record.SourceSize
                ? Fail(record, now, "Jellyfin stopped while this file was being optimized. The original is in place.")
                : Open($"Lumen can't find this file's original at {record.Source} or at {record.Original}. If its drive is offline, it's put right once it's back.");
        }

        // The original is aside.
        var final = ActualSize(record.Final);
        if (record.OptimizedSize > 0 && final == record.OptimizedSize)
        {
            Discard(record.Work);
            return record with { State = OptimizeState.Done, Reason = null, At = now };
        }

        // The new file didn't arrive whole, so the original goes back. A file in its way that is the start of the work
        // file is what a copy that was cut off left (a copy's source goes only once the copy is whole). Anything else
        // there, such as a file another program has since put in the gap, isn't Lumen's to remove.
        if (File.Exists(record.Final))
        {
            if (!IsPartOf(record.Final, record.Work))
            {
                return Open($"There's a file Lumen doesn't recognize at {record.Final}. The original is safe at {record.Original}: remove the other file and the original is put back at the next run.");
            }

            File.Delete(record.Final);
        }

        if (File.Exists(record.Source))
        {
            return Open($"There's a file at {record.Source} again. The original is safe at {record.Original}.");
        }

        Move(record.Original!, record.Source);
        Prune(Path.GetDirectoryName(record.Original!)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
        return Fail(record, now, "Jellyfin stopped while this file was being optimized. The original was put back.");
    }

    /// <summary>An interrupted job, settled with the original in the library: tried again at a later run.</summary>
    private static OptimizeRecord Fail(OptimizeRecord record, DateTimeOffset now, string why)
    {
        Discard(record.Work);
        return record with { State = OptimizeState.Failed, Reason = why, At = now, Retry = true };
    }

    private static void Move(string from, string to)
    {
        if (MoveForTests.Value is { } move)
        {
            move(from, to);
        }
        else
        {
            File.Move(from, to);
        }
    }

    /// <summary>The link a finished or open job's files would be reached through, if there is one: a folder that was
    /// Lumen's own when the job was made and has since been pointed somewhere else.</summary>
    private static string? Linked(OptimizeRecord record)
    {
        var hidden = Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!;
        return Link(hidden, record.Work) ?? (record.Original is null ? null : Link(hidden, record.Original));
    }

    private static bool IsLink(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.Exists && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Can't be shown to be a real folder: not worked in.
            return true;
        }
    }

    /// <summary>Removes the folders a moved or deleted file leaves empty, up to (not including) Lumen's own.</summary>
    private static void Prune(string folder, string stopAt)
    {
        try
        {
            while (OptimizePaths.Under(folder, stopAt) && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
                folder = Path.GetDirectoryName(folder)!;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind does no harm.
        }
    }
}
