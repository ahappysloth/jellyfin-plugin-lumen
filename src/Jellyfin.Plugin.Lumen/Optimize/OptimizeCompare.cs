using System.Globalization;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What asking for a piece of both versions came to: one of its parts, or none when there's no such result.</summary>
/// <param name="Found">Whether there is such a result.</param>
/// <param name="Problem">Why it can't be made.</param>
/// <param name="Clip">The clip, ready to send; its file is deleted once this is closed.</param>
/// <param name="Percent">How far it has got, while it's still being made.</param>
public sealed record CompareClip(bool Found, string? Problem = null, Stream? Clip = null, double Percent = 0);

/// <summary>
/// Shows an optimized file against its original while both are there: a short piece of the two as one video, the
/// original above the optimized one, for a page that shows one half at a time. One video can't drift apart, so what's
/// seen on switching is the difference between the two files and nothing else. Both halves are converted alike, to what
/// every browser plays; neither file is changed. One is made at a time, at low priority, and it's kept only until it
/// has been sent.
/// </summary>
public sealed class OptimizeCompare : IDisposable
{
    /// <summary>How long a clip lasts, in seconds.</summary>
    public const int ClipSeconds = 20;

    /// <summary>The widest a half is shown: H.264 has no level most devices play for two 4K pictures in one.</summary>
    internal const int MostWide = 1920;

    private const int MostHigh = 1080;

    /// <summary>How much sooner than the clip a file is read: FFmpeg finds its place in one without an index by
    /// guessing, and can begin a keyframe or two late, as it does in any file whose first frame comes after the place
    /// asked for.</summary>
    private const int LeadIn = 10;

    /// <summary>What a clip's file name starts with, so that no other file is taken for one.</summary>
    private const string Named = "lumen-clip-";

    private static readonly TimeSpan QuietLimit = TimeSpan.FromSeconds(60);

    /// <summary>What a picture is multiplied by, in FFmpeg's words, to be no larger than that.</summary>
    private static readonly string Fit = $"min(1\\,min({MostWide}/(iw*sar)\\,{MostHigh}/ih))";

    private readonly IOptimizeJournal _journal;
    private readonly IOptimizeHost _host;
    private readonly IOptimizeTools _tools;
    private readonly TimeProvider _time;
    private readonly ILogger<OptimizeCompare> _logger;
    private readonly string _folder;
    private readonly Lock _lock = new();
    private Job? _job;
    private Task? _making;
    private bool _cleared;
    private bool _disposed;

    public OptimizeCompare(IOptimizeJournal journal, IOptimizeHost host, IOptimizeTools tools, IApplicationPaths paths, TimeProvider time, ILogger<OptimizeCompare> logger)
    {
        _journal = journal;
        _host = host;
        _tools = tools;
        _time = time;
        _logger = logger;
        _folder = Path.Combine(paths.CachePath, "lumen-compare");
    }

    /// <summary>Gets or sets how long a request waits for its clip before it's told how far that has got, and asks
    /// again: short enough for any proxy in between, and for the page to show progress.</summary>
    internal TimeSpan AnswerWithin { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets or sets how long a clip is left to the page that asked for it, once that was told "not yet", before
    /// another one may take its place: that page asks again, but not in the same instant.</summary>
    internal TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets how long a clip nobody asks about any more goes on being made, or is kept.</summary>
    internal TimeSpan KeptFor { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The result whose two versions a title in the library can be compared by; null when there is none.</summary>
    /// <param name="itemId">The title's item id.</param>
    public string? ResultOf(Guid itemId)
    {
        // By where its file is: Jellyfin gives a title a new id when the optimized file has a new name. An original in
        // the library, its copy in another folder, is that title too.
        if (_host.PathOf(itemId) is not { } path)
        {
            return null;
        }

        return _journal.All().LastOrDefault(r => r.Comparable && OptimizePaths.Same(r.Copy ? r.Source : r.Final, path))?.Id;
    }

    /// <summary>What there is to compare.</summary>
    /// <param name="id">The result's id.</param>
    /// <param name="cancellationToken">Stops looking.</param>
    /// <returns>Whether there is such a result, and either what there is or why it can't be compared.</returns>
    public async Task<(bool Found, string? Problem, OptimizeCompareDto? Pair)> LookAsync(string id, CancellationToken cancellationToken)
    {
        if (_journal.Find(id) is not { } record)
        {
            return (false, null, null);
        }

        try
        {
            var (original, optimized) = Pair(record);
            var facts = await ProbeAsync(optimized, cancellationToken).ConfigureAwait(false);
            var was = await ProbeAsync(original, cancellationToken).ConfigureAwait(false);
            return (true, null, new OptimizeCompareDto(
                record.Id,
                record.Name,
                Math.Min(Length(was), Length(facts)),
                ClipSeconds,
                record.SourceSize,
                record.OptimizedSize,
                was.VideoCodec!,
                facts.VideoCodec!,
                facts.Width,
                facts.Height,
                TooLarge(facts)));
        }
        catch (CompareException e)
        {
            return (true, e.Message, null);
        }
    }

    /// <summary>A piece of both versions: asked for again until it's there.</summary>
    /// <param name="id">The result's id.</param>
    /// <param name="at">Where in the film it starts, in whole seconds.</param>
    /// <param name="detail">For a picture too large to be shown whole: its middle at full size, not all of it
    /// made smaller.</param>
    /// <param name="cancellationToken">The request, given up when the page is closed or asks for another piece.</param>
    public async Task<CompareClip> ClipAsync(string id, int at, bool detail, CancellationToken cancellationToken)
    {
        if (_journal.Find(id) is not { } record)
        {
            return new CompareClip(false);
        }

        var key = (id, at, detail);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var answerBy = Task.Delay(AnswerWithin, _time, wait.Token);
        try
        {
            while (true)
            {
                Job? job = null;
                Job? before = null;
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return new CompareClip(true, "Jellyfin is stopping.");
                    }

                    if (_job is null || (_job.Key != key && _job.Waiting == 0 && _time.GetElapsedTime(_job.LeftAt) >= Grace))
                    {
                        // Nobody is waiting for the one before, so it makes room.
                        before = _job;
                        _job = new Job(key);
                        _job.Made = MakeAsync(record, _job, _making);
                        _making = _job.Made;
                    }

                    if (_job.Key == key)
                    {
                        job = _job;
                        job.Waiting++;
                    }
                }

                // Out of the lock: what waits for it goes on from here.
                before?.Dispose();
                if (job is null)
                {
                    // Someone else's is in the way. Not counted as waiting for that one, which would keep it there.
                    if (answerBy.IsCompleted)
                    {
                        return new CompareClip(true);
                    }

                    await Task.WhenAny(Task.Delay(TimeSpan.FromMilliseconds(100), _time, wait.Token), answerBy).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                try
                {
                    await Task.WhenAny(job.Made, answerBy).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!job.Made.IsCompleted)
                    {
                        return new CompareClip(true, Percent: job.Percent);
                    }

                    var made = await job.Made.ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (_job != job)
                        {
                            // Taken by another request for the same piece.
                            continue;
                        }

                        _job = null;
                        job.Taken = true;
                    }

                    job.Dispose();
                    return made.File is null ? new CompareClip(true, made.Problem) : Open(made.File);
                }
                finally
                {
                    Leave(job, cancellationToken.IsCancellationRequested);
                }
            }
        }
        finally
        {
            await wait.CancelAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        Job? last;
        lock (_lock)
        {
            _disposed = true;
            last = _job;
            _job = null;
        }

        last?.Dispose();
    }

    /// <summary>FFmpeg's arguments for a clip.</summary>
    internal static IReadOnlyList<string> Build(ComparePart original, ComparePart optimized, bool detail, int threads, string output)
    {
        string[] limit = threads > 0 ? ["-threads", threads.ToString(CultureInfo.InvariantCulture)] : [];
        return
        [
            "-hide_banner", "-nostdin", "-y", "-v", "error", "-progress", "pipe:1", "-nostats",

            // Times as they are in each file: left to itself, FFmpeg counts a transport stream's from its first stream or
            // from the video's, by how far in it's read from.
            "-copyts",
            .. limit, .. Input(original),
            .. limit, .. Input(optimized),

            // Each frame of the original is put with the one nearest it in time: the containers round times differently, a
            // file may lack a frame the other has, and frames needn't be evenly spaced.
            "-filter_complex",
            $"[0:v:{original.VideoOrdinal}]{Half(original)},pad=iw:ih*2[a];[1:v:{optimized.VideoOrdinal}]{Half(optimized)}[b];"
                + "[a][b]overlay=y=H/2:shortest=1:format=yuv420:ts_sync_mode=nearest,setpts=PTS-STARTPTS[v]",
            "-map", "[v]", "-an", "-sn", "-dn",
            .. limit,

            // Good enough that what's seen is the two files and not this conversion, up to a size a page can fetch.
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-maxrate", "40M", "-bufsize", "80M", "-pix_fmt", "yuv420p", "-fps_mode", "passthrough",
            "-movflags", "+faststart", "-f", "mp4", output,
        ];

        static string[] Input(ComparePart part)
        {
            // FFmpeg takes a place in a file as counted from its start, whatever its times are.
            var into = part.From - part.Start;
            var indexed = Path.GetExtension(part.Path).ToUpperInvariant() is ".MKV" or ".MP4" or ".M4V" or ".MOV" or ".WEBM";
            var seek = into <= LeadIn ? 0 : indexed ? into : into - LeadIn;
            return [.. seek > 0 ? ["-ss", Number(seek)] : Array.Empty<string>(), "-t", Number(into - seek + ClipSeconds), "-i", part.Path];
        }

        static string Number(double seconds) => seconds.ToString("0.######", CultureInfo.InvariantCulture);

        // Times count from the clip's start in both.
        string Half(ComparePart part) =>
            $"trim=start={Number(part.From)}:end={Number(part.From + ClipSeconds)},settb=1/90000,setpts=PTS-{Number(part.From)}/TB,"
            + (detail
                ? $"crop=min(iw\\,{MostWide}):min(ih\\,{MostHigh})"
                : $"scale=w=round(iw*sar*{Fit}/2)*2:h=round(ih*{Fit}/2)*2,setsar=1");
    }

    /// <summary>ffprobe's arguments for the times of the frames just after a point in a file.</summary>
    internal static IReadOnlyList<string> FrameTimes(string path, int videoOrdinal, double from) =>
    [
        "-v", "error", "-select_streams", "v:" + videoOrdinal.ToString(CultureInfo.InvariantCulture),
        "-read_intervals", string.Create(CultureInfo.InvariantCulture, $"{from:0.###}%{from + 1:0.###}"),
        "-show_entries", "packet=pts_time", "-print_format", "csv=p=0", path,
    ];

    /// <summary>The middle of the first frame at or after a point, so both files, whose times may differ by a hair,
    /// begin with the frame after it; the point itself when the times don't say.</summary>
    internal static double BetweenFrames(string output, double from)
    {
        var times = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => double.TryParse(line.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ? time : double.NaN)
            .Where(time => time >= from)
            .Distinct()
            .Order()
            .Take(2)
            .ToList();
        return times.Count == 2 ? (times[0] + times[1]) / 2 : from;
    }

    private static bool TooLarge(MediaFacts facts) => facts.Width > MostWide || facts.Height > MostHigh;

    private static double Length(MediaFacts facts) => facts.VideoSeconds ?? facts.Seconds ?? 0;

    private static CompareClip Open(string file)
    {
        try
        {
            return new CompareClip(true, Clip: new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Delete(file);
            return new CompareClip(true, $"The clip couldn't be read back: {e.Message}");
        }
    }

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Cleared with the folder, the first time a clip is made after Jellyfin starts.
        }
    }

    /// <summary>Where the two versions are, each known to be the file on record: what's seen here is what an admin goes
    /// by in deleting an original.</summary>
    private static (string Original, string Optimized) Pair(OptimizeRecord record)
    {
        if (!record.Comparable)
        {
            throw new CompareException("The original isn't kept any more, so there's nothing to compare.");
        }

        var original = record.Original ?? record.Source;
        if (!OptimizeFiles.IsOriginal(record, original))
        {
            throw new CompareException(File.Exists(original)
                ? "The original has changed since it was optimized, so the two can't be compared."
                : $"Lumen can't find the original at {original}. If its drive is offline, try again once it's back.");
        }

        if (!OptimizeFiles.IsOptimized(record, record.Final))
        {
            throw new CompareException(File.Exists(record.Final)
                ? "The optimized file has been replaced or changed since, so the two can't be compared."
                : $"Lumen can't find the optimized file at {record.Final}. If its drive is offline, try again once it's back.");
        }

        return (original, record.Final);
    }

    private async Task<(string? File, string? Problem)> MakeAsync(OptimizeRecord record, Job job, Task? before)
    {
        // Out of the lock it's started under.
        await Task.Yield();
        if (before is not null)
        {
            await before.ConfigureAwait(false);
        }

        var file = Path.Combine(_folder, Named + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            job.Stopped.ThrowIfCancellationRequested();
            var (original, optimized) = Pair(record);
            var was = await ProbeAsync(original, job.Stopped).ConfigureAwait(false);
            var now = await ProbeAsync(optimized, job.Stopped).ConfigureAwait(false);
            var from = Math.Clamp(job.Key.At, 0, Math.Max(0, Math.Min(Length(was), Length(now)) - ClipSeconds));

            from += was.EncodedFromSeconds;
            var times = await RunAsync(_host.FfprobePath, FrameTimes(original, was.VideoOrdinal, from), null, job.Stopped).ConfigureAwait(false);
            from = BetweenFrames(times.Output, from);
            Clear();
            Directory.CreateDirectory(_folder);
            var result = await RunAsync(
                _host.FfmpegPath,
                Build(new(original, was.VideoOrdinal, from, was.StartSeconds), new(optimized, now.VideoOrdinal, from - was.EncodedFromSeconds, now.StartSeconds), job.Key.Detail && TooLarge(now), _host.Threads, file),
                line => job.Percent = Percent(line) ?? job.Percent,
                job.Stopped).ConfigureAwait(false);
            if (result.Ok && new FileInfo(file) is { Exists: true, Length: > 0 })
            {
                // An Undo, or anything else that swaps a file while it's read, can put the same version in both halves.
                return _journal.Find(record.Id) is { } still && Pair(still) == (original, optimized)
                    ? (file, null)
                    : throw new CompareException("The files changed while the clip was made. Try again.");
            }

            Delete(file);
            _logger.LogWarning("Lumen couldn't make a clip to compare {Name}: {Error}", record.Name, result.Errors);
            return (null, "Jellyfin's FFmpeg couldn't make the clip" + (result.LastError.Length > 0 ? $": {result.LastError}" : ".") + " Try another moment.");
        }
        catch (CompareException e)
        {
            Delete(file);
            return (null, e.Message);
        }
        catch (OperationCanceledException)
        {
            Delete(file);
            return (null, "Stopped.");
        }
        catch (Exception e)
        {
            Delete(file);
            _logger.LogWarning(e, "Lumen couldn't make a clip to compare {Name}", record.Name);
            return (null, $"The clip couldn't be made: {e.Message}");
        }

        static double? Percent(string line) =>
            line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), CultureInfo.InvariantCulture, out var microseconds)
                ? Math.Clamp(microseconds / 10_000d / ClipSeconds, 0, 100)
                : null;
    }

    private async Task<MediaFacts> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var result = await RunAsync(_host.FfprobePath, OptimizeCommand.Probe(path), null, cancellationToken).ConfigureAwait(false);
        return result.Ok && OptimizeProbe.Parse(result.Output) is { VideoCodec: not null } facts
            ? facts
            : throw new CompareException($"Jellyfin's ffprobe couldn't read {Path.GetFileName(path)}.");
    }

    private async Task<ToolResult> RunAsync(string? program, IReadOnlyList<string> arguments, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        // A tool is started before it's stopped: not for a clip that was given up in the meantime.
        cancellationToken.ThrowIfCancellationRequested();
        return program is null
            ? throw new CompareException("Jellyfin has no FFmpeg to make a clip with.")
            : await _tools.RunAsync(program, arguments, onOutput, QuietLimit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes away what was left when Jellyfin stopped, once: only clips, by the names Lumen gives them, and
    /// never through a link, which may lead to someone's films.</summary>
    private void Clear()
    {
        if (_cleared)
        {
            return;
        }

        _cleared = true;
        if (Directory.Exists(_folder) && !OptimizeFiles.IsLink(_folder))
        {
            foreach (var left in Directory.EnumerateFiles(_folder, Named + "*.mp4").Where(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f)[Named.Length..], "N", out _)))
            {
                Delete(left);
            }
        }
    }

    /// <summary>A request has gone: with none left, the clip is dropped, at once when the page gave it up, else when it
    /// isn't asked about again.</summary>
    private void Leave(Job job, bool givenUp)
    {
        int turn;
        lock (_lock)
        {
            if (--job.Waiting > 0 || _job != job)
            {
                return;
            }

            turn = ++job.Turn;
            job.LeftAt = _time.GetTimestamp();
        }

        _ = DropAsync();

        async Task DropAsync()
        {
            if (!givenUp)
            {
                await Task.Delay(KeptFor, _time).ConfigureAwait(false);
            }

            lock (_lock)
            {
                if (_job != job || job.Waiting > 0 || job.Turn != turn)
                {
                    return;
                }

                _job = null;
            }

            job.Dispose();
        }
    }

    /// <summary>One of the two files, and where to read it from.</summary>
    /// <param name="Path">The file.</param>
    /// <param name="VideoOrdinal">Which of its video streams is the film.</param>
    /// <param name="From">Where the clip starts, by the file's own times, in seconds.</param>
    /// <param name="Start">The time the file starts at.</param>
    internal sealed record ComparePart(string Path, int VideoOrdinal, double From, double Start);

    private sealed class CompareException(string message) : Exception(message);

    /// <summary>A clip being made, or made and not fetched yet.</summary>
    private sealed class Job((string Id, int At, bool Detail) key) : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public (string Id, int At, bool Detail) Key { get; } = key;

        public CancellationToken Stopped => _stop.Token;

        public Task<(string? File, string? Problem)> Made { get; set; } = Task.FromResult<(string?, string?)>((null, null));

        public double Percent { get; set; }

        /// <summary>Gets or sets how many requests are waiting for it.</summary>
        public int Waiting { get; set; }

        /// <summary>Gets or sets how often it was left with none.</summary>
        public int Turn { get; set; }

        /// <summary>Gets or sets when that last was.</summary>
        public long LeftAt { get; set; }

        /// <summary>Gets or sets a value indicating whether its file is on its way to the page.</summary>
        public bool Taken { get; set; }

        /// <summary>Stops making it, and takes away what was made unless that was fetched.</summary>
        public void Dispose()
        {
            _stop.Cancel();
            _ = Made.ContinueWith(
                made =>
                {
                    _stop.Dispose();
                    if (!Taken && made.IsCompletedSuccessfully && made.Result.File is { } file)
                    {
                        Delete(file);
                    }
                },
                TaskScheduler.Default);
        }
    }
}
