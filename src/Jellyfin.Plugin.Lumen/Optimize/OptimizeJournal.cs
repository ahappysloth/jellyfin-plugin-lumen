using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Lumen.Storage;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>Where one file's optimizing stands.</summary>
public enum OptimizeState
{
    /// <summary>The swap was about to start or under way when this was written: if it's still here when Jellyfin starts,
    /// the swap was interrupted and is put right from what's on disk.</summary>
    Swapping,

    /// <summary>The new file is in place, and the original kept (until it's deleted).</summary>
    Done,

    /// <summary>The new file wasn't smaller, or its size couldn't be told: the original stays, untouched.</summary>
    NoSaving,

    /// <summary>The encode or one of its checks failed, or the run was cut short: the original stays, untouched.</summary>
    Failed,

    /// <summary>An admin put the original back.</summary>
    Undone,
}

/// <summary>The optimizer's record of what it has done.</summary>
public interface IOptimizeJournal
{
    /// <summary>Gets a value indicating whether the journal could be read. When it couldn't, nothing is optimized: the
    /// file on disk may hold the only record of where originals are.</summary>
    bool Usable { get; }

    /// <summary>Every record, oldest first.</summary>
    IReadOnlyList<OptimizeRecord> All();

    OptimizeRecord? Find(string id);

    /// <summary>Adds a record, or replaces the one with its id. Written to disk before it returns.</summary>
    /// <exception cref="IOException">The journal couldn't be written: the caller mustn't go on to move files.</exception>
    void Save(OptimizeRecord record);

    /// <summary>Adds or replaces several records in one write.</summary>
    /// <exception cref="IOException">The journal couldn't be written.</exception>
    void SaveAll(IReadOnlyList<OptimizeRecord> records);

    /// <summary>What the journal knows of a file that would stop it being a candidate for a codec.</summary>
    /// <param name="codec">The codec.</param>
    /// <param name="quality">The quality files would be optimized at now: one that saved nothing at a higher quality is
    /// worth another try.</param>
    /// <param name="now">The time, by which a file waiting to be tried again (<see cref="OptimizeRecord.RetryAfter"/>)
    /// is still waiting or not; with none given, it's taken as still waiting.</param>
    Func<StorageFile, OptimizeSkip> History(string codec, string quality, DateTimeOffset? now = null);
}

/// <summary>What Lumen did with one file: enough to say so, to not do it twice, and to undo it.</summary>
/// <param name="Id">The job's id.</param>
/// <param name="ItemId">The title's item id.</param>
/// <param name="Name">"Heat (1995)".</param>
/// <param name="Source">Where the original was in the library.</param>
/// <param name="Final">Where the optimized file is (or would have gone).</param>
/// <param name="Original">Where the original was moved aside to; null when the library was left alone.</param>
/// <param name="Work">The job's work file.</param>
/// <param name="SourceSize">The original's bytes.</param>
/// <param name="OptimizedSize">The new file's bytes; 0 when there never was one.</param>
/// <param name="FromCodec">The original's video codec.</param>
/// <param name="ToCodec">The codec asked for.</param>
/// <param name="Encoder">The FFmpeg encoder used.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Reason">Why, for NoSaving and Failed.</param>
/// <param name="At">When it got to this state.</param>
/// <param name="OriginalDeletedAt">When the kept original was deleted; null while it's kept.</param>
/// <param name="Retry">Whether the file is to be tried again although this attempt failed, saved nothing or was undone:
/// the failure was a passing one (an interrupted run or swap), or an admin asked.</param>
/// <param name="SourcePrint">The original's <see cref="OptimizeFiles.Print"/>, taken just before the swap; null when
/// there was no swap.</param>
/// <param name="OptimizedPrint">The new file's, likewise.</param>
/// <param name="Undoing">Whether an Undo of this job was begun and isn't known to have finished: like a swap, it's on
/// record before a file moves, and is settled from what's on disk if it's still here at the next run.</param>
/// <param name="OriginalDueAt">Set when an admin agreed to delete this original although its optimized file was since
/// replaced in the library: from when a run may delete it. Until then it's only held, and can be kept after all.
/// With no agreement it's the day until which no run deletes the original for its age: set when an agreement is taken
/// back, when an Undo asked for the original and didn't get it back, and when it turned up again after being on record
/// as deleted (<see cref="OptimizeFiles.SparedUntil"/>).</param>
/// <param name="ReplacedSeen">The agreement itself: the <see cref="OptimizeFiles.ReplacedBy"/> of the file the admin
/// agreed for. The original goes only while that same file is still the one in the library; null once the agreement
/// is taken back.</param>
/// <param name="RetryAfter">Set on a try that is to be made again when the tries before it for the same file ended that
/// way too (<see cref="OptimizeRules.Paced"/>): from when a run may try the file again by itself. Null: at the next
/// run.</param>
/// <param name="Drive">The drive attached at the very folder the original was in
/// (<see cref="OptimizeFiles.Drive"/>) when this job's files were last about to be moved; null when that was no
/// drive of its own. It can only be seen while the drive is there, and is what tells the empty folder it leaves when
/// it's offline from one the move itself emptied. Null too in a history written before this was noted.</param>
/// <param name="Quality">The quality asked for (<see cref="OptimizeSettings.Quality"/>); null in a history written
/// before there was a choice, when it was Standard.</param>
public sealed record OptimizeRecord(
    string Id,
    Guid ItemId,
    string Name,
    string Source,
    string Final,
    string? Original,
    string Work,
    long SourceSize,
    long OptimizedSize,
    string FromCodec,
    string ToCodec,
    string Encoder,
    OptimizeState State,
    string? Reason,
    DateTimeOffset At,
    DateTimeOffset? OriginalDeletedAt = null,
    bool Retry = false,
    string? SourcePrint = null,
    string? OptimizedPrint = null,
    bool Undoing = false,
    DateTimeOffset? OriginalDueAt = null,
    string? ReplacedSeen = null,
    DateTimeOffset? RetryAfter = null,
    OptimizeDrive? Drive = null,
    string? Quality = null)
{
    /// <summary>Gets a value indicating whether the original is still kept aside, to be put back or deleted. Not while
    /// an Undo of it is half-done: where it is then is for recovery to find out.</summary>
    [JsonIgnore]
    public bool OriginalKept => State == OptimizeState.Done && Original is not null && OriginalDeletedAt is null && !Undoing;

    /// <summary>Gets a value indicating whether the kept original is held to be deleted: agreed to, and not yet gone.</summary>
    [JsonIgnore]
    public bool Held => OriginalKept && OriginalDueAt is not null && ReplacedSeen is not null;

    /// <summary>Gets a value indicating whether the optimized file is a copy in another folder, the library's own
    /// file left where it was.</summary>
    [JsonIgnore]
    public bool Copy => State == OptimizeState.Done && Original is null;

    /// <summary>Gets a value indicating whether both versions are there to be compared: the original kept aside, or left
    /// in the library with the optimized file in another folder.</summary>
    [JsonIgnore]
    public bool Comparable => OriginalKept || Copy;

    /// <summary>Gets the bytes this file's optimizing freed, or will once its original is deleted. A copy in another
    /// folder frees nothing: the library's file is still there. Nor is anything counted while an Undo is half-done.</summary>
    [JsonIgnore]
    public long Saved => State == OptimizeState.Done && Original is not null && !Undoing ? Math.Max(0, SourceSize - OptimizedSize) : 0;
}

/// <summary>
/// Keeps the records in a JSON file in Jellyfin's data folder. It's written before files are moved and again after, so
/// an interrupted swap is always on record, and it's never overwritten when it can't be read, nor by a history begun
/// while it only looked missing.
/// </summary>
public sealed class OptimizeJournal : IOptimizeJournal
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly ILogger<OptimizeJournal> _logger;
    private List<OptimizeRecord>? _records;
    private bool _unreadable;

    // No file was found at the first read, and none has been written since.
    private bool _absent;

    public OptimizeJournal(IApplicationPaths paths, ILogger<OptimizeJournal> logger)
        : this(Path.Combine(paths.DataPath, "lumen", "optimize.json"), logger)
    {
    }

    internal OptimizeJournal(string path, ILogger<OptimizeJournal> logger)
    {
        _path = path;
        _logger = logger;
    }

    public bool Usable
    {
        get
        {
            lock (_lock)
            {
                Records();
                return !_unreadable;
            }
        }
    }

    public IReadOnlyList<OptimizeRecord> All()
    {
        lock (_lock)
        {
            return Records().ToList();
        }
    }

    public OptimizeRecord? Find(string id)
    {
        lock (_lock)
        {
            return Records().Find(r => r.Id == id);
        }
    }

    public void Save(OptimizeRecord record) => SaveAll([record]);

    public void SaveAll(IReadOnlyList<OptimizeRecord> records)
    {
        lock (_lock)
        {
            var current = Records();
            if (_unreadable)
            {
                throw new IOException($"Lumen's optimizer history at {_path} couldn't be read, so it isn't being changed.");
            }

            var next = current.ToList();
            foreach (var record in records)
            {
                var at = next.FindIndex(r => r.Id == record.Id);
                if (at >= 0)
                {
                    next[at] = record;
                }
                else
                {
                    next.Add(record);
                }
            }

            Write(next);
            _records = next;
        }
    }

    public Func<StorageFile, OptimizeSkip> History(string codec, string quality, DateTimeOffset? now = null)
    {
        var bySource = new Dictionary<string, OptimizeRecord>(OptimizePaths.Comparer);
        var byFinal = new Dictionary<string, OptimizeRecord>(OptimizePaths.Comparer);
        foreach (var record in All())
        {
            // Oldest first, so the newest record for a path is the one left.
            bySource[record.Source] = record;
            if (record.State == OptimizeState.Done)
            {
                byFinal[record.Final] = record;
            }
        }

        return file =>
        {
            if (file.Path is null)
            {
                return OptimizeSkip.None;
            }

            // The optimized file itself, should the rules not already leave it alone.
            if (byFinal.TryGetValue(file.Path, out var done) && done.OptimizedSize == file.Size)
            {
                return OptimizeSkip.AlreadyOptimized;
            }

            // A record is about the file it was made for: one of another size at the same path is a different file.
            if (!bySource.TryGetValue(file.Path, out var record) || record.SourceSize != file.Size)
            {
                return OptimizeSkip.None;
            }

            // One to be tried again is a candidate; but not before its time, when its tries keep ending that way.
            return record.State switch
            {
                OptimizeState.Undone when !record.Retry => OptimizeSkip.Undone,

                // Jellyfin's database can still describe the original for a while after the optimized file took its
                // place (or went to another folder): either way this file is done.
                OptimizeState.Done or OptimizeState.Swapping => OptimizeSkip.AlreadyOptimized,

                // Too big at a higher quality says nothing of a lower one's file.
                OptimizeState.NoSaving when OptimizeRules.Finer(record.Quality) > OptimizeRules.Finer(quality) => OptimizeSkip.None,
                OptimizeState.Failed or OptimizeState.NoSaving when record.ToCodec == codec && (!record.Retry || (record.RetryAfter is { } after && !(now >= after))) => OptimizeSkip.TriedBefore,
                _ => OptimizeSkip.None,
            };
        };
    }

    private List<OptimizeRecord> Records()
    {
        if (_records is not null)
        {
            return _records;
        }

        try
        {
            _records = Read() is { } text
                ? JsonSerializer.Deserialize<List<OptimizeRecord>>(text, Json) ?? throw new JsonException("It holds no list of records.")
                : [];

            // A record without its paths can't be acted on, and dropping it would lose where an original is.
            if (_records.Exists(r => r is not { Id: not null, Source: not null, Final: not null, Work: not null, Name: not null }))
            {
                throw new JsonException("One of its records is incomplete.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Left exactly as it is: it may be the only record of where kept originals are.
            _logger.LogError("Lumen couldn't read its optimizer history at {Path}, so the optimizer won't run: {Message}", _path, e.Message);
            _unreadable = true;
            _records = [];
        }

        return _records;
    }

    /// <summary>
    /// Reads the file by opening it, which says why when it can't be: asking first whether it exists answers "no" for
    /// a file that is only out of reach.
    /// </summary>
    /// <returns>Its text, or null when there's no history yet.</returns>
    private string? Read()
    {
        try
        {
            return File.ReadAllText(_path);
        }
        catch (FileNotFoundException)
        {
            _absent = true;
            return null;
        }
        catch (DirectoryNotFoundException) when (Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(_path))))
        {
            // Lumen's own folder not made yet, in a data folder that's there: a first run. With the data folder
            // itself missing, nothing can be said about what it holds.
            _absent = true;
            return null;
        }
    }

    private void Write(List<OptimizeRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, records, Json);

            // On the disk before the move: a power cut then can't leave an empty file in place of the old one.
            stream.Flush(true);
        }

        if (!_absent)
        {
            File.Move(temp, _path, true);
            return;
        }

        // The first write of a history begun from nothing never replaces a file: one that's there now was only out of
        // reach at the first read, and may be the only record of where kept originals are.
        try
        {
            File.Move(temp, _path, false);
        }
        catch (IOException) when (File.Exists(_path))
        {
            File.Delete(temp);
            _unreadable = true;
            _logger.LogError("Lumen's optimizer history at {Path} wasn't there when Lumen first looked and is now, so it isn't being changed and the optimizer won't run. Restart Jellyfin to read it.", _path);
            throw new IOException($"Lumen's optimizer history at {_path} wasn't there when Lumen first looked and is now, so it isn't being changed. Restart Jellyfin to read it.");
        }

        _absent = false;
    }
}
