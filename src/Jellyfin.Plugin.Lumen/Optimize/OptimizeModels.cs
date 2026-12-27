namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>The preview, or where the scan behind it has got to (as <c>StorageStatusDto</c>).</summary>
/// <param name="State">Ready, Computing (Preview is from the previous scan, if any) or Failed.</param>
/// <param name="Preview">What optimizing would do; null until the first scan finishes.</param>
/// <param name="Error">Why the last scan failed (Failed only).</param>
public sealed record OptimizePreviewStatusDto(string State, OptimizePreviewDto? Preview, string? Error);

/// <summary>What optimizing the libraries to a codec would do. An estimate from Jellyfin's database: no file is read.</summary>
/// <param name="Codec">The target the preview is for: <c>hevc</c> or <c>h264</c>.</param>
/// <param name="ComputedAt">When the scan behind it finished.</param>
/// <param name="Candidates">The files that would be re-encoded, counted once each.</param>
/// <param name="Skipped">The files that wouldn't, by reason; only reasons with files.</param>
/// <param name="Libraries">Each library with candidates, in the server's order.</param>
/// <param name="Biggest">The candidates with the most to save, largest saving first.</param>
public sealed record OptimizePreviewDto(
    string Codec,
    DateTimeOffset ComputedAt,
    OptimizeTotalDto Candidates,
    IReadOnlyList<OptimizeSkipDto> Skipped,
    IReadOnlyList<OptimizeLibraryDto> Libraries,
    IReadOnlyList<OptimizeCandidateDto> Biggest);

/// <summary>Files that would be re-encoded, added up.</summary>
/// <param name="Files">How many files.</param>
/// <param name="Size">Their bytes now.</param>
/// <param name="EstimatedSize">About their bytes once optimized.</param>
public sealed record OptimizeTotalDto(int Files, long Size, long EstimatedSize);

/// <summary>The files left alone for one reason.</summary>
/// <param name="Reason">An <see cref="OptimizeSkip"/> name.</param>
/// <param name="Files">How many files are left alone for it.</param>
/// <param name="Size">Their bytes, over those with a known size.</param>
public sealed record OptimizeSkipDto(string Reason, int Files, long Size);

public sealed record OptimizeLibraryDto(Guid Id, string Name, OptimizeTotalDto Candidates);

/// <summary>One file that would be re-encoded.</summary>
/// <param name="Id">The title's item id (its details page).</param>
/// <param name="Name">"Heat (1995)", "The Wire S01E02".</param>
/// <param name="Size">Bytes now.</param>
/// <param name="EstimatedSize">About its bytes once optimized.</param>
/// <param name="Codec">The codec bucket (H264, HEVC, AV1, Other).</param>
/// <param name="CodecName">The codec as ffprobe names it, so "Other" can say which.</param>
/// <param name="Resolution">The resolution bucket (SD, 720p, 1080p, 4K).</param>
/// <param name="Bitrate">Bits per second.</param>
public sealed record OptimizeCandidateDto(
    Guid Id,
    string Name,
    long Size,
    long EstimatedSize,
    string Codec,
    string? CodecName,
    string Resolution,
    long? Bitrate);

/// <summary>What the optimizer is doing and has done.</summary>
/// <param name="Running">Whether a run is under way.</param>
/// <param name="Paused">Whether it's waiting for playback to end before the next file.</param>
/// <param name="Current">The file being optimized.</param>
/// <param name="Percent">How far through that file, 0–100.</param>
/// <param name="SecondsLeft">About how long that file still has; null when that can't be said yet.</param>
/// <param name="Done">Files finished this run.</param>
/// <param name="Total">Files this run set out to do.</param>
/// <param name="Message">How the last run ended, or what's stopping the optimizer.</param>
/// <param name="Totals">Everything optimized so far.</param>
/// <param name="Recent">The latest files with the last tries of each (<see cref="OptimizeResultDto.Tries"/> counts
/// them all), each file's newest try first. Interrupted files are listed even when they aren't among the latest, and
/// so are files that failed, and ones that wait to be tried again, up to as many again of each.</param>
/// <param name="More">How many older files aren't listed though something can still be done with them, or is to be.</param>
/// <param name="ScannedAt">When the library scan these results were compared with finished; null before the first.</param>
public sealed record OptimizeStatusDto(
    bool Running,
    bool Paused,
    string? Current,
    double? Percent,
    double? SecondsLeft,
    int Done,
    int Total,
    string? Message,
    OptimizeDoneDto Totals,
    IReadOnlyList<OptimizeResultDto> Recent,
    int More = 0,
    DateTimeOffset? ScannedAt = null);

/// <summary>Everything optimized so far.</summary>
/// <param name="Files">Files with an optimized version in their place in the library.</param>
/// <param name="Saved">The bytes that freed, or will once the originals are deleted.</param>
/// <param name="OriginalsKept">How many originals are still kept.</param>
/// <param name="OriginalsSize">Their bytes.</param>
/// <param name="Copies">Optimized copies made in another folder, the library's files left as they were.</param>
/// <param name="CopiesSize">Their bytes: space used, not freed, until the library's own files are removed.</param>
/// <param name="Undoable">How many results can still be undone, listed or not.</param>
/// <param name="Interrupted">Files whose swap was interrupted and is put right at the next run.</param>
/// <param name="Retryable">How many results an admin can ask to have tried again, listed or not.</param>
/// <param name="OriginalsSet">Stands for exactly the originals kept now. Deleting them all takes it back, so what's
/// deleted is what the admin was shown and agreed to, not what's there by the time the request arrives. Leaves out
/// the ones already held to be deleted.</param>
/// <param name="OriginalsHeld">How many of the kept originals are held to be deleted: agreed to though their file was
/// since replaced, and kept one more day in which that can be taken back.</param>
/// <param name="OriginalsHeldSize">The held originals' bytes.</param>
/// <param name="OriginalsHeldUntil">From when the first of them may be deleted, at the first run after it: each has
/// its own day, counted from when it was agreed to.</param>
/// <param name="Before">The bytes of the originals of <paramref name="Files"/>, kept or not. Of a file optimized more
/// than once, only the last time counts, here and in <paramref name="Saved"/> and <paramref name="After"/>.</param>
/// <param name="After">The bytes of their optimized versions.</param>
public sealed record OptimizeDoneDto(
    int Files,
    long Saved,
    int OriginalsKept,
    long OriginalsSize,
    int Copies,
    long CopiesSize,
    int Undoable,
    int Interrupted,
    int Retryable = 0,
    string OriginalsSet = "",
    int OriginalsHeld = 0,
    long OriginalsHeldSize = 0,
    DateTimeOffset? OriginalsHeldUntil = null,
    long Before = 0,
    long After = 0);

/// <summary>What became of one file.</summary>
/// <param name="Id">The result's id, for Undo and deleting its original.</param>
/// <param name="ItemId">The title's item id.</param>
/// <param name="Name">"Heat (1995)".</param>
/// <param name="State">An <see cref="OptimizeState"/> name.</param>
/// <param name="SourceSize">The original's bytes.</param>
/// <param name="OptimizedSize">The new file's bytes; 0 when there never was one.</param>
/// <param name="Reason">Why it wasn't optimized, when it wasn't.</param>
/// <param name="At">When.</param>
/// <param name="CanUndo">Whether the original can be put back.</param>
/// <param name="OriginalKept">Whether its original is still kept (and can be deleted).</param>
/// <param name="Retry">Whether the file is going to be tried again.</param>
/// <param name="CanRetry">Whether an admin can ask for it to be tried again.</param>
/// <param name="KeptUntil">Until when "delete after" leaves the kept original alone, however old it is; null when only
/// its age counts.</param>
/// <param name="File">Stands for the library file: the same on every try of one file.</param>
/// <param name="Tries">How many tries of that file there have been, listed or not.</param>
/// <param name="Gone">Whether a file that has its original in place has since left the library, or another has taken its place: nothing is
/// left to try again.</param>
/// <param name="Quality">The quality it was re-encoded at.</param>
/// <param name="CanRedo">Whether it can be made again from its kept original, at the quality saved now.</param>
public sealed record OptimizeResultDto(
    string Id,
    Guid ItemId,
    string Name,
    string State,
    long SourceSize,
    long OptimizedSize,
    string? Reason,
    DateTimeOffset At,
    bool CanUndo,
    bool OriginalKept,
    bool Retry,
    bool CanRetry,
    DateTimeOffset? KeptUntil = null,
    string File = "",
    int Tries = 1,
    bool Gone = false,
    string Quality = OptimizeSettings.Standard,
    bool CanRedo = false);

/// <summary>A title's two versions, for the page that shows one against the other.</summary>
/// <param name="Id">The result's id.</param>
/// <param name="Name">"Heat (1995)".</param>
/// <param name="Seconds">How long the film runs.</param>
/// <param name="ClipSeconds">How long a piece of it lasts.</param>
/// <param name="OriginalSize">The original's bytes.</param>
/// <param name="OptimizedSize">The optimized file's bytes.</param>
/// <param name="OriginalCodec">The original's video codec, as FFmpeg names it.</param>
/// <param name="OptimizedCodec">The optimized file's.</param>
/// <param name="Width">Their picture's width in pixels.</param>
/// <param name="Height">Its height.</param>
/// <param name="Detail">Whether the picture is too large to be shown whole at full size, so its middle can be asked
/// for instead.</param>
public sealed record OptimizeCompareDto(
    string Id,
    string Name,
    double Seconds,
    int ClipSeconds,
    long OriginalSize,
    long OptimizedSize,
    string OriginalCodec,
    string OptimizedCodec,
    int Width,
    int Height,
    bool Detail);

/// <summary>Which result a title in the library can be compared by.</summary>
/// <param name="Id">The result's id; null when there's nothing to compare.</param>
public sealed record OptimizeComparableDto(string? Id);

/// <summary>How far a piece of both versions has got.</summary>
/// <param name="Percent">0 to 100.</param>
public sealed record OptimizeClipDto(double Percent);

/// <summary>The kept originals already past a number of days.</summary>
/// <param name="Count">How many.</param>
/// <param name="Size">Their bytes.</param>
public sealed record OptimizeDueDto(int Count, long Size);

/// <summary>What deleting originals did.</summary>
/// <param name="Deleted">How many were deleted.</param>
/// <param name="Freed">The bytes that freed.</param>
/// <param name="Problems">Why any were kept.</param>
/// <param name="Replaced">Originals kept because another file is now where the optimized one was (an upgrade, or
/// an edit): at most as many as one question can name. Each is deleted only when the admin agrees to that one.</param>
/// <param name="ReplacedMore">How many such originals come after these, to be asked about next.</param>
/// <param name="Held">How many originals of replaced files are now held to be deleted, a day from now.</param>
/// <param name="HeldSize">The bytes those take until then.</param>
public sealed record OptimizeDeletedDto(
    int Deleted,
    long Freed,
    IReadOnlyList<string> Problems,
    IReadOnlyList<OptimizeReplacedDto>? Replaced = null,
    int ReplacedMore = 0,
    int Held = 0,
    long HeldSize = 0);

/// <summary>A kept original whose optimized file was since replaced in the library: what the admin is asked about,
/// and what they send back to agree.</summary>
/// <param name="Id">The result's id.</param>
/// <param name="Name">The title's name, for the question.</param>
/// <param name="File">Where its file is in the library, which tells two versions of one title apart.</param>
/// <param name="Size">The original's bytes.</param>
/// <param name="Seen">The fingerprint of the file that's in the library now. Sent back with the agreement, so the
/// original goes only if that is still the file there.</param>
public sealed record OptimizeReplacedDto(string Id, string? Name, long Size, string Seen, string? File = null);
