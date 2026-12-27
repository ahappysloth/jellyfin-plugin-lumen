using System.Security.Cryptography;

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

/// <summary>What became of an Undo.</summary>
/// <param name="Problem">Why the original isn't back; null when it is.</param>
/// <param name="Open">Whether files were moved and couldn't all be put back as they were: the Undo stays on record as
/// begun, and is finished from what's on disk at the next run.</param>
public readonly record struct UndoOutcome(string? Problem, bool Open = false);

/// <summary>A drive attached at a folder, as far as it can be known again: a disk, a share, a container's volume. While
/// one is offline its folder is there and empty, and a container is given the host's empty folder in its place, attached
/// like the drive itself: that's on some other disk, which these tell apart.</summary>
/// <param name="Format">Its kind of file system, as the system names it, and for ZFS on Linux the dataset's name.</param>
/// <param name="Size">Its bytes, free or not.</param>
public sealed record OptimizeDrive(string Format, long Size)
{
    // What a disk formatted this way says of its size stays put. On the others (a ZFS pool, a share, several disks
    // shown as one) it can move with what's stored, this job's own files included, so only the kind is compared.
    private static readonly HashSet<string> Steady = new(["ext2", "ext3", "ext4", "xfs", "btrfs", "f2fs", "apfs", "hfs", "ntfs", "ntfs3", "exfat", "vfat", "msdos", "fuseblk"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether another look found the same drive, as far as can be told: a small difference in size is what
    /// btrfs sets aside for itself.</summary>
    public bool Is(OptimizeDrive? other) =>
        other is not null
        && string.Equals(Format, other.Format, StringComparison.OrdinalIgnoreCase)
        && (!Steady.Contains(Format) || Math.Abs(Size - other.Size) <= Size / 100);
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
/// or for the optimized file when it has the size and the <see cref="Print"/> the journal recorded for it, and a file
/// is only ever cleared as a leftover when it's byte for byte the start of the one being moved. After Optimisarr's
/// <c>ReplacementService</c> (GPL-3.0; see LICENSES/optimisarr.txt): the original is moved aside first, then the new
/// file moved in, and put back if that fails.
/// </summary>
public static class OptimizeFiles
{
    /// <summary>The file Jellyfin reads as "don't scan this folder".</summary>
    public const string IgnoreFile = ".ignore";

    /// <summary>How long "delete after" leaves an original alone once an Undo of it failed, or once it turned up again
    /// after being on record as deleted.</summary>
    public static readonly TimeSpan SpareFor = TimeSpan.FromDays(7);

    /// <summary>Why an original an admin's press is waiting for wasn't deleted.</summary>
    internal const string AskedFor = "It was asked for just now, so its original was kept.";

    // Before a work file's name, for the optimized file an Undo sets aside.
    private const string UndoPrefix = "undo-";

    // Before a job's id, for the note that its held original is kept after all.
    private const string KeepPrefix = "keep-";

    /// <summary>
    /// Gets the one lock every change to a media file is made under, held from reading a job's record, through its
    /// moves, to saving the record again: a run's swap, an Undo and a delete can't then interleave.
    /// </summary>
    public static Lock Gate { get; } = new();

    /// <summary>Gets the seam tests use to make one move fail, or fail after it has happened, as a dropped share
    /// does. Never set outside tests.</summary>
    internal static AsyncLocal<Action<string, string>?> MoveForTests { get; } = new();

    /// <summary>Gets the seam tests use to make a rename fail as it does between two disks, so the move becomes a
    /// copy. Never set outside tests.</summary>
    internal static AsyncLocal<Action<string, string>?> RenameForTests { get; } = new();

    /// <summary>Gets the seam tests use to make writing a file through to the disk fail, as a disk or share that
    /// refuses it does. Never set outside tests.</summary>
    internal static AsyncLocal<Func<string, bool>?> FlushForTests { get; } = new();

    /// <summary>Seam for tests: told of each file once it was read for its fingerprint, so a test can have another
    /// program change something at that moment.</summary>
    internal static AsyncLocal<Action<string>?> PrintedForTests { get; } = new();

    /// <summary>Gets the seam tests use to say which folders are drives of their own just now, as the system lists
    /// them, and what each is. Never set outside tests.</summary>
    internal static AsyncLocal<Func<IReadOnlyDictionary<string, OptimizeDrive>>?> DrivesForTests { get; } = new();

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

    /// <summary>Whether two folder paths come to the same folder, links followed. True when that can't be found out:
    /// asked before making a folder that mustn't be made where another is waited on.</summary>
    public static bool SameFolder(string a, string b) =>
        OptimizePaths.Same(a, b) || RealPath(a) is not { } realA || RealPath(b) is not { } realB || OptimizePaths.Same(realA, realB);

    /// <summary>
    /// A path with every link on the way to it followed, the folders and the file itself; null when that can't be
    /// found out. Two paths that come to the same thing here are one file, however they are spelled.
    /// </summary>
    /// <param name="path">A full path; the file needn't exist.</param>
    /// <param name="depth">How many links deep this already is: a link that leads back into itself ends as null.</param>
    public static string? RealPath(string path, int depth = 0)
    {
        const int MaxDepth = 40;
        if (depth > MaxDepth)
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path);
            var real = Path.GetPathRoot(full) ?? string.Empty;
            foreach (var part in full[real.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                real = Path.Combine(real, part);
                FileSystemInfo info = Directory.Exists(real) ? new DirectoryInfo(real) : new FileInfo(real);
                if (info.LinkTarget is null)
                {
                    continue;
                }

                // Where it leads may itself lie behind a link.
                if (info.ResolveLinkTarget(true) is not { } target || RealPath(target.FullName, depth + 1) is not { } followed)
                {
                    return null;
                }

                real = followed;
            }

            return real;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The drive attached at the very folder a file is directly in, or null when that folder is no drive of its own or
    /// it can't be told.
    /// </summary>
    /// <param name="path">The file's full path; it needn't exist.</param>
    public static OptimizeDrive? Drive(string path)
    {
        if (RealPath(Path.GetDirectoryName(path)!) is not { } folder)
        {
            return null;
        }

        try
        {
            if (DrivesForTests.Value is { } drives)
            {
                return drives().GetValueOrDefault(folder);
            }

            if (OperatingSystem.IsLinux())
            {
                // Read from the system's own list: DriveInfo takes a folder with a space in its name, or one with two
                // things attached at it, for another drive.
                return MountedAs(File.ReadLines("/proc/self/mounts"), folder) is { } format ? new OptimizeDrive(format, new DriveInfo(folder).TotalSize) : null;
            }

            // Only a listed drive is asked about: on Windows, DriveInfo throws for a folder on a network path.
            return DriveInfo.GetDrives().FirstOrDefault(d => OptimizePaths.Same(d.Name, folder)) is { } drive ? new OptimizeDrive(drive.DriveFormat, drive.TotalSize) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The kind of file system Linux lists as attached at a folder, or null when none is: the last one listed,
    /// which is the one on top. A ZFS dataset comes with its name: with one offline, what a container is given in its
    /// place is most often a folder of the dataset above it, ZFS as well.</summary>
    public static string? MountedAs(IEnumerable<string> mounts, string folder)
    {
        // These four characters are listed as a backslash and three digits.
        var listed = folder.Replace("\\", "\\134", StringComparison.Ordinal).Replace(" ", "\\040", StringComparison.Ordinal)
            .Replace("\t", "\\011", StringComparison.Ordinal).Replace("\n", "\\012", StringComparison.Ordinal);
        return mounts.Select(line => line.Split(' ')).LastOrDefault(part => part.Length > 2 && part[1] == listed) is { } mount
            ? mount[2] == "zfs" ? $"zfs {mount[0]}" : mount[2]
            : null;
    }

    /// <summary>
    /// A file's fingerprint: its length and a hash of blocks spread evenly through it, first and last included (the
    /// whole of a small file). Two files of one length are told apart by it without reading either end to end, so it
    /// can be asked before every move and delete. It answers "is this still that file", not "is every byte as it
    /// was": a change that falls between two blocks of a large file isn't seen. Null when the file is missing or
    /// can't be read.
    /// </summary>
    public static string? Print(string path)
    {
        const int Block = 64 * 1024;
        const int Blocks = 32;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var length = file.Length;
            hash.AppendData(BitConverter.GetBytes(length));
            var buffer = new byte[Block];
            if (length <= (long)Block * Blocks)
            {
                int read;
                while ((read = file.Read(buffer)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                }
            }
            else
            {
                for (var i = 0; i < Blocks; i++)
                {
                    // The last one ends where the file does.
                    file.Position = i == Blocks - 1 ? length - Block : (length - Block) / (Blocks - 1) * i;
                    file.ReadExactly(buffer);
                    hash.AppendData(buffer);
                }
            }

            PrintedForTests.Value?.Invoke(path);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a file is the start of another and no more: what a copy that was cut off leaves behind. It's how Lumen
    /// tells its own leftover from a file something else put at the same path, which is never Lumen's to delete. Shorter
    /// than the whole file, and byte for byte what the whole file starts with (an empty file counts: there is nothing
    /// in it to lose). Read to its end, which is affordable because it's only asked after a move failed or was
    /// interrupted. False when either can't be read.
    /// </summary>
    /// <param name="part">The file that may be a leftover.</param>
    /// <param name="whole">The file it would be a copy of.</param>
    /// <param name="orAll">Whether a copy that got to the end counts too: a move can copy a whole file and then fail
    /// to take the first one away.</param>
    public static bool IsPartOf(string part, string whole, bool orAll = false)
    {
        const int Chunk = 1024 * 1024;

        // One file under two names (a folder or file on the way that is a link) reads as a perfect copy of itself,
        // and deleting "the copy" would delete the only one. Where that can't be ruled out, it's not a leftover.
        if (OptimizePaths.Same(part, whole) || RealPath(part) is not { } partReal || RealPath(whole) is not { } wholeReal || OptimizePaths.Same(partReal, wholeReal))
        {
            return false;
        }

        try
        {
            using var partial = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            using var full = new FileStream(whole, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            if (partial.Length > full.Length || (partial.Length == full.Length && !orAll))
            {
                return false;
            }

            var one = new byte[Chunk];
            var other = new byte[Chunk];
            for (var left = partial.Length; left > 0;)
            {
                var take = (int)Math.Min(Chunk, left);
                partial.ReadExactly(one, 0, take);
                full.ReadExactly(other, 0, take);
                if (!one.AsSpan(0, take).SequenceEqual(other.AsSpan(0, take)))
                {
                    return false;
                }

                left -= take;
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The day an original is left alone until by "delete after", from now: one that an Undo asked for and
    /// didn't get back, or that was on record as deleted and turned up again. Never sooner than a day it was already
    /// promised.</summary>
    public static DateTimeOffset SparedUntil(OptimizeRecord record, DateTimeOffset now) =>
        record.OriginalDueAt is { } promised && promised > now + SpareFor ? promised : now + SpareFor;

    /// <summary>Where an Undo sets a job's optimized file aside while the original goes back.</summary>
    public static string UndoAside(OptimizeRecord record) =>
        Path.Combine(Path.GetDirectoryName(record.Work)!, UndoPrefix + Path.GetFileName(record.Work));

    /// <summary>
    /// Where it's noted that a job's held original is kept after all, when the history couldn't take that down: an
    /// empty file in Lumen's folder beside the original. That's the media's disk, not the history's, so the note is
    /// there when the history's disk refuses writes, and still there after a restart, which memory isn't.
    /// </summary>
    public static string KeepNote(OptimizeRecord record) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!, KeepPrefix + record.Id);

    /// <summary>Leaves the note that this job's held original is kept after all. Never throws.</summary>
    /// <returns>Whether the note is there.</returns>
    public static bool NoteKept(OptimizeRecord record)
    {
        lock (Gate)
        {
            try
            {
                // An id is part of the note's name, so only one made the way Lumen makes them; and nothing is written
                // through a folder of Lumen's that has since been pointed somewhere else.
                if (!IsId(record.Id) || Linked(record) is not null)
                {
                    return false;
                }

                var note = KeepNote(record);
                if (!File.Exists(note))
                {
                    File.WriteAllBytes(note, []);
                }

                return Flush(note);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Whether this job's held original is to be taken as noted kept after all. Anything at the note's path counts,
    /// and so does not being able to tell: only a path that is plainly not there says there's no note.
    /// </summary>
    public static bool KeptByNote(OptimizeRecord record)
    {
        return IsId(record.Id) && Exists(KeepNote(record)) != false;
    }

    /// <summary>Takes the note away again, once the history says what it said (or the admin agreed afresh). Never
    /// throws.</summary>
    /// <returns>Whether no note is left, as <see cref="KeptByNote"/> sees it.</returns>
    public static bool ForgetKept(OptimizeRecord record)
    {
        lock (Gate)
        {
            try
            {
                if (!IsId(record.Id))
                {
                    return true;
                }

                // Nothing is deleted through a folder of Lumen's that has since been pointed somewhere else.
                if (Linked(record) is null)
                {
                    File.Delete(KeepNote(record));
                }

                return !KeptByNote(record);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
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

    /// <summary>Deletes a job's work file, unless its folder has been made a link to another since the job began:
    /// what's at that path then isn't Lumen's.</summary>
    public static void DiscardWork(OptimizePlan plan)
    {
        if (Link(plan.Hidden, plan.Work) is null)
        {
            Discard(plan.Work);
        }
    }

    /// <summary>Why no work file can be written in a job's folder, found out by writing one; null when it can. Never
    /// throws. Under a name of its own: a leftover something else has open would read as a folder that can't be
    /// written. It's named as a work file is, so one that can't be taken away again is swept like them.</summary>
    public static string? WorkProblem(OptimizePlan plan)
    {
        if (Link(plan.Hidden, plan.Work) is { } link)
        {
            return $"{link} is a link to another folder.";
        }

        var trial = Path.Combine(Path.GetDirectoryName(plan.Work)!, Guid.NewGuid().ToString("N") + Path.GetExtension(plan.Work));
        try
        {
            using (var stream = new FileStream(trial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
                stream.Flush(true);
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
        finally
        {
            Discard(trial);
        }
    }

    /// <summary>
    /// Has the disk take a file's bytes now. A file checked while part of it was only in memory could come back
    /// shorter after a power cut, once it has taken the original's place.
    /// </summary>
    /// <returns>Whether it's on the disk.</returns>
    public static bool Flush(string path)
    {
        if (FlushForTests.Value is { } flush)
        {
            return flush(path);
        }

        // A file Jellyfin may read but not write can still be flushed through a handle opened for reading, where the
        // system allows that (not on Windows).
        FileAccess[] ways = OperatingSystem.IsWindows() ? [FileAccess.ReadWrite] : [FileAccess.ReadWrite, FileAccess.Read];
        foreach (var access in ways)
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, access, FileShare.Read);
                RandomAccess.FlushToDisk(handle);
                return true;
            }
            catch (UnauthorizedAccessException) when (access != ways[^1])
            {
                // Tried the other way.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Clears what an interrupted run or Undo left in a work folder: the files named the way Lumen names its own,
    /// except the work files of jobs still open, which are kept. A file of any other name was put there by someone
    /// else, and may be their only copy of it.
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

            // Known by name, which a job's id makes its own: the same folder reached by another path (a library folder
            // added twice, a folder for optimized files now set through a link) still holds the same open job's file.
            var names = keep.Select(Path.GetFileName).ToHashSet(OptimizePaths.Comparer);
            foreach (var file in Directory.EnumerateFiles(work))
            {
                if (!names.Contains(Path.GetFileName(file)) && IsWorkName(file))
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
    /// <param name="drive">The original's folder's <see cref="Drive"/>.</param>
    public static PlaceResult Place(OptimizePlan plan, FileStamp read, long verified, OptimizeDrive? drive = null)
    {
        var originalSize = ActualSize(plan.Source);
        var optimizedSize = ActualSize(plan.Work);
        var verdict = OptimizeVerifier.CompareSizes(originalSize, optimizedSize);
        if (verdict != SizeVerdict.Smaller)
        {
            DiscardWork(plan);
            return new PlaceResult(false, verdict, originalSize, optimizedSize, null);
        }

        // Nothing is moved into the empty folder a drive leaves when it goes offline part-way.
        void Attached()
        {
            if (Offline(plan.Source, drive))
            {
                throw new IOException($"The drive at {Path.GetDirectoryName(plan.Source)} looks offline.");
            }
        }

        PlaceResult Refuse(string problem)
        {
            DiscardWork(plan);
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
            // Where a move is a copy (across disks) it can leave one behind, cut off or whole. Only that is cleared: a
            // file that isn't the one being moved, as far as it goes, got there some other way (in the moment since the
            // checks above) and isn't Lumen's.
            if (!replacing)
            {
                if (IsPartOf(plan.Final, plan.Work, orAll: true))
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
            Attached();
            Move(plan.Work, plan.Final);
            return new PlaceResult(true, verdict, originalSize, optimizedSize, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The new file didn't get there: what there is of it goes, and the original goes straight back.
            if (IsPartOf(plan.Final, plan.Work, orAll: true))
            {
                Discard(plan.Final);
            }

            try
            {
                Attached();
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
    /// file is still the one Lumen wrote: a file someone has since replaced isn't Lumen's to remove; and only when the
    /// file that would be left is whole: the kept original as it was, or, for a copy in another folder, the library's
    /// own file still there.
    /// </summary>
    /// <param name="record">The job.</param>
    /// <param name="begin">Called once every check has passed, just before the first file moves, to put the Undo on
    /// record; when it answers false nothing is moved. Not called for a copy in another folder, whose Undo is one
    /// delete.</param>
    /// <returns>Whether it's undone, and otherwise why not: with nothing changed, unless it says the Undo is open.</returns>
    public static UndoOutcome Undo(OptimizeRecord record, Func<bool>? begin = null)
    {
        if (record.State != OptimizeState.Done)
        {
            return new("Only a finished optimization can be undone.");
        }

        try
        {
            var there = File.Exists(record.Final);
            if (there && !IsOptimized(record, record.Final))
            {
                // Said only of what was looked at: another file there that can be read, and the original still kept.
                return new(record.OriginalKept && ReplacedBy(record) is not null && KeepsOriginal(record)
                    ? $"The file at {record.Final} is no longer the one Lumen wrote (it was replaced or changed since), so the original wasn't put back over it. The original is still kept, and “Delete kept originals” can remove it."
                    : "The optimized file has changed since Lumen wrote it, so nothing was touched.");
            }

            if (record.Original is null)
            {
                // Optimized into another folder: the library was never changed, so only the copy goes, and only while
                // the library still has its own file. With that gone, the copy is the only one there is.
                if (!IsOriginal(record, record.Source))
                {
                    return new($"The library's own file is no longer at {record.Source}, so the optimized copy is the only one left and was kept.");
                }

                File.Delete(record.Final);
                return default;
            }

            if (Linked(record) is { } link)
            {
                return new($"{link} is a link to another folder, so Lumen didn't move anything through it.");
            }

            if (Aliased(record) is { } alias)
            {
                return new(alias);
            }

            if (record.OriginalDeletedAt is not null || !File.Exists(record.Original))
            {
                return new("The original is no longer kept, so there's nothing to put back.");
            }

            if (!IsOriginal(record, record.Original))
            {
                return new($"The file kept at {record.Original} isn't the original as it was, so nothing was touched.");
            }

            if (!OptimizePaths.Same(record.Final, record.Source) && File.Exists(record.Source))
            {
                return new($"There's a file at {record.Source} again, so the original wasn't put back over it.");
            }

            if (NoFolder(record) is { } missing)
            {
                return new(missing);
            }

            // Never onto another file: whatever is already at the aside path isn't known to be disposable.
            if (there && File.Exists(UndoAside(record)))
            {
                return new($"An earlier Undo left a file at {UndoAside(record)}. Remove it and try again.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new($"Jellyfin couldn't read the files: {e.Message}");
        }

        if (begin is not null && !begin())
        {
            return new("Lumen couldn't note the Undo in its history, so nothing was changed.");
        }

        return FinishUndo(record);
    }

    /// <summary>
    /// Deletes a job's kept original, freeing its space. Only while the optimized file that replaced it is still in the
    /// library, unchanged and smaller: if that can't be shown, the original may be the only good copy and stays. The
    /// one exception needs the admin's say for that file: see <paramref name="seen"/>.
    /// </summary>
    /// <param name="record">The job.</param>
    /// <param name="seen">Set when the admin has agreed to delete the original of a file that was since replaced in
    /// the library: what <see cref="ReplacedBy"/> answered when they were asked. The original is then deleted only if
    /// that same file is still there, so a file that changed again after they looked is not what they agreed to.</param>
    /// <param name="wanted">Asked last of all, once the files have been read, which can take a while: whether someone
    /// has asked for this original meanwhile.</param>
    /// <returns>Null when it's deleted; otherwise why not, with nothing changed.</returns>
    public static string? DeleteOriginal(OptimizeRecord record, string? seen = null, Func<OptimizeRecord, bool>? wanted = null)
    {
        if (record.Undoing)
        {
            return "An Undo of this file was interrupted and is finished at the next run.";
        }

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

            if (seen is not null)
            {
                // The admin took the agreement back and only this note could take it down.
                if (KeptByNote(record))
                {
                    return "It was kept after all, which Lumen had noted in its folder beside the original.";
                }

                if (ReplacedProblem(record, seen) is { } problem)
                {
                    return problem;
                }

                if (wanted?.Invoke(record) == true)
                {
                    return AskedFor;
                }

                File.Delete(record.Original!);
                Prune(Path.GetDirectoryName(record.Original!)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
                return null;
            }

            // As for Undo: a file that isn't shown to be the original isn't Lumen's to delete.
            if (!IsOriginal(record, record.Original!))
            {
                return $"The file kept at {record.Original} isn't the original as it was, so it was left alone.";
            }

            // The library's file is looked at last, as in ReplacedProblem: something else may take it away while the
            // original is being read, and the original would then be the only copy. Both sizes are asked again after
            // that: a file put in either's place meanwhile isn't the one that was read.
            if (!IsOptimized(record, record.Final) || ActualSize(record.Original!) != record.SourceSize || ActualSize(record.Final) != record.OptimizedSize || OptimizeVerifier.CompareSizes(record.SourceSize, record.OptimizedSize) != SizeVerdict.Smaller)
            {
                // Gone from where Lumen put it (the title deleted, or renamed by an upgrade): the original may be the
                // only copy, so it's never deleted on that. Undo is the way on, and says so here.
                return File.Exists(record.Final)
                    ? "The optimized file is changed or no smaller, or the original changed just now, so the original was kept."
                    : $"Lumen can't find the optimized file at {record.Final}, so its original may be the only copy and was kept. If that file was moved, renamed or deleted, Undo puts the original back in the library.";
            }

            if (wanted?.Invoke(record) == true)
            {
                return AskedFor;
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
    /// Why the original of a file since replaced can't go on the admin's say for the file they were shown; null when it
    /// can. Changes nothing: asked when the admin agrees (the original is then held, not deleted), and again straight
    /// before it's deleted.
    /// </summary>
    /// <param name="record">The job.</param>
    /// <param name="seen">What <see cref="ReplacedBy"/> answered when the admin was asked.</param>
    public static string? ReplacedProblem(OptimizeRecord record, string seen)
    {
        if (record.Undoing)
        {
            return "An Undo of this file was interrupted and is finished at the next run.";
        }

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

            // Size alone doesn't show the kept file is the original, and here nothing else vouches for it.
            if (!KeepsOriginal(record))
            {
                return $"The file kept at {record.Original} isn't the original as it was, so it was left alone.";
            }

            // The library's file is looked at last: something else may be writing there (an importer), and what was
            // true a moment ago is the best that can be had.
            if (ReplacedBy(record) is not { } now)
            {
                return "There's no other file that can be read where its optimized file was, so its original was kept.";
            }

            // Reading that file takes a moment, in which another can be put in the original's place.
            if (ActualSize(record.Original!) != record.SourceSize)
            {
                return $"The file kept at {record.Original} isn't the original as it was, so it was left alone.";
            }

            return string.Equals(now, seen, StringComparison.Ordinal)
                ? null
                : "The file in the library changed again after you were asked, so its original was kept. Ask again.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Jellyfin couldn't check the files, so the original was kept: {e.Message}";
        }
    }

    /// <summary>
    /// The fingerprint of another file that is where this job's optimized file was: one that's there, is a file of its
    /// own (not a link), isn't empty, can be read and isn't the file Lumen wrote. An upgrade by Radarr or Sonarr does
    /// this, and so does editing the file. The library has moved on, so Undo has nothing to put the original back
    /// over; only the admin can say the original may go, since Lumen never checked the file that's there now. A
    /// missing, empty or unreadable file is not this: then the original may be the only copy. Nor is a link, or a
    /// file reached through a linked folder, or one with the original's own bytes: any of those may be the kept
    /// original itself under another name.
    /// </summary>
    /// <param name="record">The job.</param>
    /// <returns>That file's fingerprint; null when there is no such file, or it can't be told.</returns>
    public static string? ReplacedBy(OptimizeRecord record)
    {
        if (record is not { State: OptimizeState.Done, Original: not null, Undoing: false })
        {
            return null;
        }

        try
        {
            if (Linked(record) is not null || new FileInfo(record.Final) is not { Exists: true, LinkTarget: null } file
                || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            // Each folder from the file up to the library folder (not that one itself, which is often a link).
            var library = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
            if (library is null || !OptimizePaths.Under(record.Final, library))
            {
                return null;
            }

            for (var folder = Path.GetDirectoryName(record.Final); folder is not null && !OptimizePaths.Same(folder, library); folder = Path.GetDirectoryName(folder))
            {
                if (IsLink(folder))
                {
                    return null;
                }
            }

            // Read once and judged from that alone: a file that goes, or stops answering, part-way through is not
            // thereby "another file".
            var size = file.Length;
            if (size <= 0 || Print(record.Final) is not { } print || ActualSize(record.Final) != size)
            {
                return null;
            }

            // The same size with no fingerprint on record to compare: can't be told apart from Lumen's own.
            var same = size == record.OptimizedSize && (record.OptimizedPrint is null || string.Equals(print, record.OptimizedPrint, StringComparison.Ordinal));

            // The original's own bytes there (a hard link to it, a copy put back by hand): not something else.
            return same || string.Equals(print, record.SourcePrint, StringComparison.Ordinal) ? null : print;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether another file is where this job's optimized file was (<see cref="ReplacedBy"/>).</summary>
    /// <param name="record">The job.</param>
    /// <returns>Whether that is so; false whenever it can't be told.</returns>
    public static bool Replaced(OptimizeRecord record) => ReplacedBy(record) is not null;

    /// <summary>Whether the file kept aside is shown to be this job's original: by its fingerprint, not its size
    /// alone.</summary>
    /// <param name="record">The job.</param>
    /// <returns>Whether it is.</returns>
    public static bool KeepsOriginal(OptimizeRecord record)
    {
        try
        {
            return record is { Original: not null, SourcePrint: not null } && IsOriginal(record, record.Original);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Settles a swap that was interrupted (Jellyfin stopped, the power went, a move failed both ways), from what's on
    /// disk. A file counts as the original, or as the finished optimized file, only when it is what was recorded for
    /// it, so a file cut short by a power cut, part of a copy, or someone else's file is never taken for either.
    /// Whatever can't be told for certain is left exactly as it is and the job stays open.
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

            if (Aliased(record) is { } alias)
            {
                return record with { Reason = $"{alias} Make the one in the library a real folder or file again and this file is put right at the next run." };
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
    /// Settles an Undo that was begun and isn't known to have finished, from what's on disk: it's carried through, so
    /// the original ends up back in the library as the admin asked.
    /// </summary>
    /// <returns>The record as it now stands: Undone; Done again, with why in its reason, when the original couldn't go
    /// back and the optimized file is in its place; or still open, with why in its reason.</returns>
    public static OptimizeRecord RecoverUndo(OptimizeRecord record, DateTimeOffset now)
    {
        if (record is not { State: OptimizeState.Done, Undoing: true, Original: not null })
        {
            return record;
        }

        if (Linked(record) is { } link)
        {
            return record with { Reason = $"{link} is a link to another folder, so Lumen didn't move anything through it. Make it a real folder again and this file is put right at the next run." };
        }

        if (Aliased(record) is { } alias)
        {
            return record with { Reason = $"{alias} Make the one in the library a real folder or file again and this file is put right at the next run." };
        }

        var outcome = FinishUndo(record);
        if (outcome.Problem is null)
        {
            return record with { State = OptimizeState.Undone, Undoing = false, Reason = null, At = now };
        }

        // Closed without the original going back: the result says why, where a later look can find it.
        // An agreement to delete the original, given before the Undo, is not in force again either.
        // The admin wanted this original back, so its age alone doesn't have it deleted before they've seen this.
        return outcome.Open
            ? record with { Reason = outcome.Problem }
            : record with { Undoing = false, Retry = false, ReplacedSeen = null, OriginalDueAt = SparedUntil(record, now), Reason = outcome.Problem };
    }

    /// <summary>
    /// Brings a finished job's record back in line with the disk, for when a delete changed the files and the record
    /// couldn't then be saved, or the original was out of reach when a run looked. Changes no file.
    /// </summary>
    /// <returns>The record as the disk shows it; the same record when it's already right or can't be told.</returns>
    public static OptimizeRecord Reconcile(OptimizeRecord record, DateTimeOffset now)
    {
        if (record.State != OptimizeState.Done || record.Original is null || record.Undoing)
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
            // On record as deleted, yet there as it was: it was only out of reach (its disk offline for a moment) when
            // the record was made. It's kept after all, and Undo works again; all the more needed if the optimized
            // file has gone meanwhile.
            // An agreement to delete it doesn't come back with it: that was given for the files as they then were.
            // "Delete after" leaves it alone for some days: the page has said until now that it was gone.
            return IsOriginal(record, record.Original) ? record with { OriginalDeletedAt = null, ReplacedSeen = null, OriginalDueAt = SparedUntil(record, now) } : record;
        }

        // Lumen's folder itself out of reach says nothing about what's in it.
        if (File.Exists(record.Original) || !Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)))
        {
            return record;
        }

        // The original isn't aside any more. Back in the library, as it was: an Undo. Gone, with the optimized file
        // in place, or another file that has taken its place: a delete. Anything else (a drive that's offline) says
        // nothing.
        if (IsOriginal(record, record.Source) && (OptimizePaths.Same(record.Final, record.Source) || !File.Exists(record.Final)))
        {
            return record with { State = OptimizeState.Undone, At = now, OriginalDueAt = null, ReplacedSeen = null };
        }

        return IsOptimized(record, record.Final) || Replaced(record) ? record with { OriginalDeletedAt = now, ReplacedSeen = null } : record;
    }

    /// <summary>Whether a folder is a link to another, or can't be shown not to be.</summary>
    internal static bool IsLink(string folder)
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

    /// <summary>Whether the file at a path is this job's original: its size, and its print where one was taken.</summary>
    internal static bool IsOriginal(OptimizeRecord record, string path) => Is(path, record.SourceSize, record.SourcePrint);

    /// <summary>Whether the file at a path is this job's optimized file, likewise.</summary>
    internal static bool IsOptimized(OptimizeRecord record, string path) => Is(path, record.OptimizedSize, record.OptimizedPrint);

    /// <summary>
    /// Carries an Undo through from wherever it stands, each step looked at afresh: the optimized file steps aside so
    /// the original's path is free, the original goes back, and only then is the optimized file deleted. If the
    /// original can't go back, the optimized file is returned to its place.
    /// </summary>
    private static UndoOutcome FinishUndo(OptimizeRecord record)
    {
        var aside = UndoAside(record);
        try
        {
            // What's set aside is deleted at the end, so it has to be the optimized file, or the start of it that a copy
            // cut off left. Another program's file, which took the optimized one's place as an Undo began and was set
            // aside before that was seen, is neither: it's kept until someone has moved it, wherever the original is
            // by now.
            if (File.Exists(aside) && !IsOptimized(record, aside) && !IsPartOf(aside, record.Final, orAll: true))
            {
                return new(Unrecognized(record, aside), true);
            }

            var home = IsOriginal(record, record.Source);
            if (!home)
            {
                if (!IsOriginal(record, record.Original!))
                {
                    return new($"Lumen can't find this file's original at {record.Source} or at {record.Original}. If its drive is offline, the Undo is finished once it's back.", true);
                }

                // Looked at before anything moves: with a file in the way, the optimized one stays where it plays.
                if (!OptimizePaths.Same(record.Final, record.Source) && File.Exists(record.Source)
                    && !IsPartOf(record.Source, record.Original!) && !IsPartOf(record.Source, aside))
                {
                    return new($"There's a file Lumen doesn't recognize at {record.Source}, so the original wasn't put back over it. The original is safe at {record.Original}.", true);
                }

                var steppedAside = false;
                if (IsOptimized(record, record.Final))
                {
                    if (File.Exists(aside))
                    {
                        // What an earlier go at this left when its copy was cut off (anything else was turned away
                        // above).
                        File.Delete(aside);
                    }

                    // Not made again here: an interrupted file may be waiting on this folder, which is on a drive that's
                    // offline, and would take its being there for its own work file being gone.
                    if (Path.GetDirectoryName(aside) is { } work && !Directory.Exists(work))
                    {
                        return new($"Lumen's folder at {work}, where it sets the optimized file aside, can't be seen, as when a drive is offline, so nothing was changed. Try again once the drive is back. If you removed the folder yourself (and only then), make an empty folder there and try again.");
                    }

                    try
                    {
                        Move(record.Final, aside);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // A share can report an error for a move that went through: with the optimized file aside
                        // after all, the Undo carries on.
                        if (File.Exists(record.Final) || !IsOptimized(record, aside))
                        {
                            // Both files where they were: an Undo that changed nothing isn't left waiting to happen
                            // by itself some later night. Anything else stays open, for the next run to look again.
                            return IsOptimized(record, record.Final)
                                ? new($"The optimized file couldn't be set aside, so nothing was changed: {e.Message}")
                                : new($"Lumen couldn't tell whether the optimized file was set aside ({e.Message}). The original is safe at {record.Original}, and the Undo is finished at the next run.", true);
                        }
                    }

                    steppedAside = true;

                    // Another program can have put its own file there between the look and the move. What was set
                    // aside is discarded at the end, so it has to be the optimized file: anything else goes back.
                    if (File.Exists(aside) && !IsOptimized(record, aside))
                    {
                        try
                        {
                            Move(aside, record.Final);
                            return new($"The file at {record.Final} was replaced as the Undo began, so nothing was changed.");
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            return new($"{Unrecognized(record, aside)} (It couldn't be moved back: {e.Message})", true);
                        }
                    }
                }

                if (File.Exists(record.Source))
                {
                    // Part of the original, from a move back that was cut off (the whole of it is still aside); or
                    // part of the optimized file, from being returned here when the original couldn't go back and that
                    // was cut off too (the whole of it is still set aside).
                    if (!IsPartOf(record.Source, record.Original!) && !IsPartOf(record.Source, aside))
                    {
                        return new($"There's a file Lumen doesn't recognize at {record.Source}, so the original wasn't put back over it. The original is safe at {record.Original}.", true);
                    }

                    File.Delete(record.Source);
                }

                // Looked at before the move, like a file in the way: an original isn't taken from where it's kept to a
                // folder that may be an offline drive's empty stand-in.
                // Whether the optimized file is aside, by this go or an earlier one, is known from here on: once a move
                // has failed for a drive that dropped out, it may not be seen there. When it can't be told (null), the
                // Undo isn't closed over it, but nor is the folder being empty put down to it.
                var isAside = steppedAside ? true : Exists(aside);
                if (NoFolder(record, emptied: isAside == true) is { } missing)
                {
                    return new(missing, true);
                }

                try
                {
                    // The title's folder can have gone with the optimized file (the title deleted, or renamed by an
                    // upgrade). It's made again.
                    Directory.CreateDirectory(Path.GetDirectoryName(record.Source)!);
                    Move(record.Original!, record.Source);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A share can report an error for a move that went through: with the original home after all,
                    // the Undo carries on. Otherwise the optimized file goes back where it was.
                    if (!IsOriginal(record, record.Source))
                    {
                        if (!steppedAside)
                        {
                            // Nothing was moved by this go; an earlier one may have left the optimized file aside,
                            // on a drive that was gone when it was first looked for and is back by now.
                            return new($"The original couldn't be moved back: {e.Message}", isAside != false || Exists(aside) != false);
                        }

                        // The optimized file isn't put in an offline drive's empty folder either: it stays aside.
                        if (Offline(record.Source, record.Drive))
                        {
                            return new($"The original couldn't be moved back ({e.Message}), and the drive at {Path.GetDirectoryName(record.Source)} looks offline. The original is safe at {record.Original}, and the Undo is finished at the next run once the drive is back.", true);
                        }

                        try
                        {
                            Move(aside, record.Final);
                            return new($"The original couldn't be moved back: {e.Message}");
                        }
                        catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                        {
                            return new($"The original couldn't be moved back ({e.Message}), nor the optimized file returned ({back.Message}). The original is safe at {record.Original}, and the Undo is finished at the next run.", true);
                        }
                    }
                }
            }

            // The original is home. A copy of it still aside is what a move that copied left when it couldn't take the
            // first one away; then the optimized file goes, wherever this Undo or an earlier go at it left it.
            if (File.Exists(record.Original!) && IsPartOf(record.Original!, record.Source, orAll: true))
            {
                // Not before the disk has all of the one that's home: it may have been read back from memory only.
                if (!Flush(record.Source))
                {
                    return new($"The original is back at {record.Source} but couldn't be written through to the disk yet, so its copy at {record.Original} is kept. The Undo is finished at the next run.", true);
                }

                File.Delete(record.Original!);
            }
            else if ((home || File.Exists(record.Original!)) && Differs(record) is { } differs)
            {
                // (With the original seen aside and moved home just now, none being left there is no riddle.)
                return new(differs, true);
            }

            // Part of the optimized file, where returning it to a path of its own was cut off.
            if (!OptimizePaths.Same(record.Final, record.Source) && IsPartOf(record.Final, aside))
            {
                File.Delete(record.Final);
            }

            Discard(aside);
            if (!OptimizePaths.Same(record.Final, record.Source) && IsOptimized(record, record.Final))
            {
                File.Delete(record.Final);
            }

            Prune(Path.GetDirectoryName(record.Original!)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
            return default;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new($"Jellyfin couldn't move the files: {e.Message}", true);
        }
    }

    private static OptimizeRecord RecoverCopy(OptimizeRecord record, DateTimeOffset now)
    {
        // Into another folder: one move, and the library was never touched.
        if (IsOptimized(record, record.Final))
        {
            if (Unwritten(record) is { } unwritten)
            {
                return record with { Reason = unwritten };
            }

            Discard(record.Work);
            return record with { State = OptimizeState.Done, Reason = null, At = now };
        }

        // The right size, and can't be read to tell whether it's the optimized file: not decided yet.
        if (record.OptimizedSize > 0 && ActualSize(record.Final) == record.OptimizedSize && Print(record.Final) is null)
        {
            return record with { Reason = $"Lumen couldn't read {record.Final} to tell whether it's the optimized file. It's looked at again at the next run." };
        }

        // The library's own file isn't there as it was (deleted, changed, or out of reach): the work file may then be
        // all there is of this title, so nothing is discarded and the job stays open, saying where that file is.
        // Nor is the work file taken for gone while its folder can't be seen (a drive that's offline shows an empty
        // folder in its place): closed then, the job's work file would be swept as a leftover once the drive is back.
        // Nor while the system won't say whether it's there (a folder Jellyfin may no longer read).
        var made = Exists(record.Work);
        if (!IsOriginal(record, record.Source) && (made != false || !Directory.Exists(Path.GetDirectoryName(record.Work))))
        {
            var lead = $"Jellyfin stopped while this file was being optimized, and the library's own file is no longer at {record.Source} as it was.";
            return record with
            {
                // The folder that can't be seen may be one the admin removed, and that has to have a way out too.
                Reason = made switch
                {
                    true => $"{lead} The optimized file Lumen made is kept at {record.Work}: move it to where you want it, or put the library's file back, and this is cleared at the next run.",
                    null => $"{lead} The optimized file Lumen made was at {record.Work}, where Lumen isn't allowed to look now, or couldn't. Let Jellyfin read that folder, then move that file to where you want it, and this is cleared at the next run.",
                    false => $"{lead} The optimized file Lumen made was at {record.Work}, in a folder that can't be seen now, as when a drive is offline. Once the drive is back, move that file to where you want it and this is cleared at the next run. If you removed the folder yourself (and only then: not while a drive is offline), make an empty folder at {Path.GetDirectoryName(record.Work)} again and this is cleared at the next run.",
                },
            };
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

        if (IsOriginal(record, record.Source))
        {
            // The original never left the library. What's aside, if it's the original as far as it goes, is a copy that
            // was cut off, or one that finished without the first being taken away: Lumen's own, and in the way of the
            // next try. (Anything else there is an earlier original, and stays.)
            if (File.Exists(record.Original!) && IsPartOf(record.Original!, record.Source, orAll: true))
            {
                // It may be the other way about, a put-back whose copy finished and was never written through: the
                // one in the library is on the disk for good before the one aside goes.
                if (!Flush(record.Source))
                {
                    return Open($"The original is at {record.Source} but couldn't be written through to the disk yet, so its copy at {record.Original} is kept for now.");
                }

                File.Delete(record.Original!);
                Prune(Path.GetDirectoryName(record.Original!)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
            }
            else if (Differs(record) is { } differs)
            {
                return Open(differs);
            }

            return Fail(record, now, "Jellyfin stopped while this file was being optimized. The original is in place.");
        }

        if (!IsOriginal(record, record.Original!))
        {
            return Open($"Lumen can't find this file's original at {record.Source} or at {record.Original}. If its drive is offline, it's put right once it's back.");
        }

        // The original is aside, whole.
        if (IsOptimized(record, record.Final))
        {
            if (Unwritten(record) is { } unwritten)
            {
                return Open(unwritten);
            }

            Discard(record.Work);
            return record with { State = OptimizeState.Done, Reason = null, At = now };
        }

        // The new file didn't arrive whole, so the original goes back. Aside, it left its folder empty if nothing else
        // was in it, so that alone is no sign of a drive offline. Asked before what's in the way is looked for, so that
        // a drive just back isn't missed by both.
        if (NoFolder(record, emptied: true) is { } missing)
        {
            return Open(missing);
        }

        // A file in its way is cleared only when it's a copy that was cut off: the start of the work file, or (where the
        // original's own path is the one in the way) the start of the original, from a put-back that was itself
        // interrupted. Anything else there, such as a file another program has since put in the gap, isn't Lumen's to
        // remove.
        foreach (var path in OptimizePaths.Same(record.Final, record.Source) ? new[] { record.Source } : [record.Final, record.Source])
        {
            if (!File.Exists(path))
            {
                continue;
            }

            if (!IsPartOf(path, record.Work) && !(OptimizePaths.Same(path, record.Source) && IsPartOf(path, record.Original!)))
            {
                return Open($"There's a file Lumen doesn't recognize at {path}. The original is safe at {record.Original}: remove the other file and the original is put back at the next run.");
            }

            File.Delete(path);
        }

        Move(record.Original!, record.Source);
        Prune(Path.GetDirectoryName(record.Original!)!, Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!);
        return Fail(record, now, "Jellyfin stopped while this file was being optimized. The original was put back.");
    }

    // Said of a file set aside for an Undo that isn't the optimized one. It isn't Lumen's to delete, nor to put back
    // over whatever may be at the path it came from by now. The way out it gives is one that works: the original's
    // own path left free, and its folder not left empty, which would read as a drive that's offline. Where the
    // original is, is said only when it was looked for and found.
    private static string Unrecognized(OptimizeRecord record, string aside) =>
        $"There's a file Lumen doesn't recognize at {aside}: it may be one another program put at {record.Final} just as an Undo began. Move it into {Path.GetDirectoryName(record.Source)} under a name other than {Path.GetFileName(record.Source)}, which is the original's, and the Undo carries on at the next run."
        + (File.Exists(record.Original) ? $" The original is safe at {record.Original}." : string.Empty);

    /// <summary>
    /// Why an original can't go back for want of its folder, or null when the folder is there or can safely be made.
    /// A title's folder that has gone (the title deleted, or renamed by an upgrade) is made again. But a drive that
    /// isn't mounted leaves an empty folder where it was (or none), and a folder made in that would be on the wrong
    /// disk, hidden once the drive is back with the original in it: so nothing is made under a folder with nothing else
    /// in it, nor is a folder on record as a drive of its own (<see cref="OptimizeRecord.Drive"/>) made again. The
    /// title's own folder with nothing in it is no different (a file that sat directly in the drive's folder), unless
    /// it's this job that emptied it, by setting the file that was there aside. Even then, a folder on record as a
    /// drive of its own has to be that drive now.
    /// </summary>
    private static string? NoFolder(OptimizeRecord record, bool emptied = false)
    {
        var folder = Path.GetDirectoryName(record.Source)!;
        var (back, then) = record.State == OptimizeState.Swapping
            ? ("this is put right at the next run once it's back", "this is put right at the next run")
            : ("try again once it's back", "try again");
        if (Directory.Exists(folder))
        {
            return (emptied && !Offline(record.Source, record.Drive)) || Directory.EnumerateFileSystemEntries(folder).Any()
                ? null
                : $"The folder {folder} is empty, as it is when a drive is offline, so the original wasn't moved there. It's safe at {record.Original}. If a drive is offline, {back}; otherwise put any file in that folder, so that it isn't empty, and {then}.";
        }

        var above = Path.GetDirectoryName(folder);
        while (above is not null && !Directory.Exists(above))
        {
            above = Path.GetDirectoryName(above);
        }

        var bare = above is null || !Directory.EnumerateFileSystemEntries(above).Any();
        return !bare && record.Drive is null
            ? null
            : $"The folder {folder} is gone{(bare ? $" and {above ?? "everything above it"} is empty" : string.Empty)}, as it is when a drive is offline, so the original wasn't moved there. It's safe at {record.Original}. If a drive is offline, {back}; otherwise make that folder, put any file in it so that it isn't empty, and {then}.";
    }

    /// <summary>Whether a file's folder, known to be this drive, isn't that drive just now and has nothing in
    /// it (or has gone). With something in it, it's taken for a folder that is used as it is. Never so of a folder
    /// that was no drive (null).</summary>
    private static bool Offline(string path, OptimizeDrive? drive)
    {
        var folder = Path.GetDirectoryName(path)!;
        return drive is not null && !drive.Is(Drive(path)) && (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any());
    }

    /// <summary>
    /// Says so when the original is both in the library and aside, each what was recorded as far as a fingerprint
    /// tells (which only samples a file), yet not the same all the way through; null when they aren't both there. A
    /// power cut can leave the copy a move made its full length with part of it never written. Which way the move was
    /// going isn't known, so neither is which of them is whole: both stay, and so does the optimized file. Asked once
    /// the two were read against each other and differed. Taking either away settles it at the next run.
    /// <para>One that can't be read just now may still be that second original, so it's said of it too: only a file
    /// known to be another one (an earlier original) is no matter.</para>
    /// </summary>
    private static string? Differs(OptimizeRecord record)
    {
        var there = Exists(record.Original!);
        if (there == false)
        {
            // Nor is one taken for gone while Lumen's folder can't be seen, as when that is on a drive that's offline.
            var work = Path.GetDirectoryName(record.Work)!;
            return Directory.Exists(work)
                ? null
                : $"This file's original is at {record.Source}, but Lumen's folder at {work}, beside which there may be another copy to check it against, can't be seen, as when a drive is offline. This is put right at the next run once the drive is back. If you removed the folder yourself (and only then: not while a drive is offline), make an empty folder there again.";
        }

        var stamp = there == true ? FileStamp.Of(record.Original!) : null;
        var print = stamp?.Size == record.SourceSize ? Print(record.Original!) : null;
        if (stamp is null || (stamp.Value.Size == record.SourceSize && print is null))
        {
            return $"This file's original is at {record.Source}, and there's a file at {record.Original} that Lumen couldn't read to tell whether it's the same one, so both are kept. Let Jellyfin read it, or move it to another folder, and this is put right at the next run.";
        }

        return stamp.Value.Size == record.SourceSize && (record.SourcePrint is null || string.Equals(print, record.SourcePrint, StringComparison.Ordinal))
            ? $"This file's original is at {record.Source} and also at {record.Original}, but the two aren't the same all the way through, or one of them couldn't be read. That can happen after a power cut, so both are kept. Delete whichever one doesn't play through, and this is put right at the next run. If you can't tell which, keep both until you can."
            : null;
    }

    /// <summary>
    /// Why an interrupted job's work file can't go yet though the optimized file is in place, or null when it can.
    /// Between two disks a move is a copy, and one Jellyfin stopped at the end of may never have been written through:
    /// the work file is then the only other copy of the new file, and goes only once the disk has all of the one in
    /// place. With no work file left (a rename, or a copy that finished) there's nothing to wait for; but one isn't
    /// taken for gone while its folder can't be seen, as when that is on a drive of its own that's offline.
    /// <para>After a power cut, writing it through shows nothing: the file in place can be its full length with part
    /// of it never written, and a fingerprint only samples it. So while the work file is here the two are read against
    /// each other to the end, and both stay where they differ: which of them is whole isn't Lumen's to guess. Taking
    /// either away settles it at the next run (the work file: the one in place stands; the one in place: the
    /// original goes back, or the library's own file is optimized again).</para>
    /// </summary>
    private static string? Unwritten(OptimizeRecord record)
    {
        switch (Exists(record.Work))
        {
            case false when Directory.Exists(Path.GetDirectoryName(record.Work)):
                return null;
            case false:
                return $"The optimized file is at {record.Final}, but Lumen's folder at {Path.GetDirectoryName(record.Work)}, which may hold another copy to check it against, can't be seen, as when a drive is offline. This is put right at the next run once the drive is back. If you removed the folder yourself (and only then: not while a drive is offline), make an empty folder there again.";
            case null:
                return $"The optimized file is at {record.Final}, but Lumen isn't allowed to look at its own copy of it at {record.Work}, or couldn't. Let Jellyfin read that folder and this is put right at the next run.";
        }

        // The same length first: the compare alone would pass a work file that only starts with the one in place.
        if (ActualSize(record.Work) is not { } length || length != ActualSize(record.Final) || !IsPartOf(record.Final, record.Work, orAll: true))
        {
            return $"The optimized file at {record.Final} isn't the same all the way through as Lumen's own copy of it at {record.Work}, or one of them couldn't be read. That can happen after a power cut, so both are kept. Delete whichever one doesn't play through, and this is put right at the next run. {(record.Original is null ? "If you can't tell which, keep both until you can." : $"If you can't tell which, delete the one at {record.Final}: the original is then put back, so nothing is lost that way.")}";
        }

        return Flush(record.Final)
            ? null
            : $"The optimized file is at {record.Final} but couldn't be written through to the disk yet, so its copy at {record.Work} is kept for now.";
    }

    /// <summary>Whether there is a file at a path: null when the system won't say, as for a folder Jellyfin may not
    /// read. <see cref="File.Exists"/> answers "no" to that, which would have a file taken for gone.</summary>
    private static bool? Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>An interrupted job, settled with the original in the library: tried again at a later run.</summary>
    private static OptimizeRecord Fail(OptimizeRecord record, DateTimeOffset now, string why)
    {
        Discard(record.Work);
        return record with { State = OptimizeState.Failed, Reason = why, At = now, Retry = true };
    }

    /// <summary>Whether a file is named as Lumen names a work file: a job's id, or that after the prefix of an
    /// optimized file an Undo set aside, as one of the kinds of file an encode writes.</summary>
    private static bool IsWorkName(string path)
    {
        // The two kinds of file an encode writes; as the original spelled it, so in either case.
        if (Path.GetExtension(path).ToLowerInvariant() is not (".mkv" or ".mp4"))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(path);
        var id = name.StartsWith(UndoPrefix, StringComparison.Ordinal) ? name[UndoPrefix.Length..] : name;
        return id.Length == 32 && id.All(char.IsAsciiHexDigitLower);
    }

    // A job's id as Lumen makes them, and so safe as part of a file's name.
    private static bool IsId(string id) => id.Length == 32 && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool Is(string path, long size, string? print) =>
        size > 0 && ActualSize(path) == size && (print is null || string.Equals(Print(path), print, StringComparison.Ordinal));

    /// <summary>
    /// Moves one file, never onto another. On one disk that's a rename: nothing is copied, so nothing can be cut off
    /// part-way. Between two disks it has to be a copy, and the first file is deleted only once the copy is whole and
    /// the disk has all of it: a copy still in memory when the power went would otherwise leave neither. A copy that
    /// fails takes what it wrote away again, so a failed move has moved nothing.
    /// </summary>
    private static void Move(string from, string to)
    {
        if (MoveForTests.Value is { } move)
        {
            move(from, to);
            return;
        }

        try
        {
            if (RenameForTests.Value is { } rename)
            {
                rename(from, to);
            }
            else
            {
                // Renames a file as it does a folder and, unlike File.Move, doesn't turn into a copy by itself on
                // Linux or macOS. Windows may still copy between two volumes under one drive letter, unflushed.
                Directory.Move(from, to);
            }

            return;
        }
        catch (IOException) when (File.Exists(from) && !File.Exists(to))
        {
            // Not one disk (or a share that won't rename): a copy.
        }

        try
        {
            File.Copy(from, to);

            // Both sizes read, and the same: a size that can't be read is no reason to think the copy is whole.
            if (!Flush(to) || FileStamp.Of(from) is not { } first || FileStamp.Of(to)?.Size != first.Size)
            {
                throw new IOException($"The copy at {to} couldn't be written through to the disk.");
            }

            File.Delete(from);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only what this copy wrote: a file something else put there in the meantime isn't the start of this one.
            if (File.Exists(from) && IsPartOf(to, from, orAll: true))
            {
                Discard(to);
            }

            throw;
        }
    }

    /// <summary>The link a finished or open job's files would be reached through, if there is one: a folder that was
    /// Lumen's own when the job was made and has since been pointed somewhere else.</summary>
    private static string? Linked(OptimizeRecord record)
    {
        var hidden = Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!;
        return Link(hidden, record.Work) ?? (record.Original is null ? null : Link(hidden, record.Original));
    }

    /// <summary>
    /// Says so when a path of this job's in the library leads into a folder of Lumen's, or onto one of this job's own
    /// files: the title's folder (or the file) has been made a link to where Lumen keeps its side. On one of the job's
    /// own files, the two look like a file and its perfect copy, and settling the job would delete "one of them";
    /// anywhere else in there, a file put "back in the library" would land among Lumen's own, where nothing plays it
    /// and leftovers are cleared. Also said when it can't be found out where the path leads.
    /// </summary>
    private static string? Aliased(OptimizeRecord record)
    {
        // The folder the job's files are under: the library's folder, or the one optimized copies go in.
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(record.Work)!)!)!;
        foreach (var library in OptimizePaths.Same(record.Final, record.Source) ? new[] { record.Source } : [record.Source, record.Final])
        {
            // Where the path leads, and where a file put at it would land: a link for the file itself can lead back
            // out of a folder that is Lumen's.
            if (RealPath(library) is not { } there || RealPath(Path.GetDirectoryName(library)!) is not { } folder)
            {
                return $"Lumen couldn't find out where {library} really is, so it left it alone.";
            }

            // Held against where that folder itself really is, not against the path as written: a folder named like
            // Lumen's above the library, on either side of a link, is then neither missed nor mistaken for one. Not
            // asked of the library's file when optimized copies go to another folder: nothing is moved to it.
            if (OptimizePaths.Under(library, root))
            {
                if (RealPath(root) is not { } whole)
                {
                    return $"Lumen couldn't find out where {root} really is, so it left {library} alone.";
                }

                var given = HiddenParts(whole);
                if (HiddenParts(there) > given || HiddenParts(folder) > given)
                {
                    return $"{library} leads into one of Lumen's own folders through a link, so Lumen left it alone.";
                }
            }

            foreach (var own in new[] { record.Original, record.Work, UndoAside(record) })
            {
                if (own is null || OptimizePaths.Same(library, own))
                {
                    continue;
                }

                if (RealPath(own) is not { } here)
                {
                    return $"Lumen couldn't find out where {own} really is, so it left it alone.";
                }

                if (OptimizePaths.Same(there, here))
                {
                    return $"{library} and {own} are one and the same file, reached through a link, so Lumen left it alone.";
                }
            }
        }

        return null;
    }

    /// <summary>How many of a path's parts are a folder of Lumen's.</summary>
    private static int HiddenParts(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Count(part => string.Equals(part, OptimizePaths.HiddenFolder, StringComparison.OrdinalIgnoreCase));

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
