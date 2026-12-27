using System.Globalization;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>A Jellyfin that is whatever the test says it is.</summary>
internal sealed class FakeHost : IOptimizeHost
{
    public string? FfmpegPath { get; set; } = FakeTools.Ffmpeg;

    public string? FfprobePath { get; set; } = FakeTools.Ffprobe;

    public string? HardwareAcceleration { get; set; }

    public string? VaapiDevice { get; set; }

    public int Threads { get; set; }

    public List<string> Folders { get; } = [];

    /// <summary>Gets the libraries a folder is in, for the ones not in Movies alone.</summary>
    public Dictionary<string, Guid[]> LibrariesOf { get; } = [];

    public HashSet<string> MissingEncoders { get; } = [];

    public bool Playing { get; set; }

    public List<string> Changed { get; } = [];

    /// <summary>Gets where each title's file is, for the titles there are.</summary>
    public Dictionary<Guid, string> Titles { get; } = [];

    /// <summary>Gets how big Jellyfin has each file on record.</summary>
    public Dictionary<string, long> Sizes { get; } = [];

    /// <summary>Runs as a file's size is asked for.</summary>
    public Action? DuringSizeOf { get; set; }

    public bool HasEncoder(string name) => !MissingEncoders.Contains(name);

    public IReadOnlyList<string> LibraryFolders() => Folders;

    public IReadOnlyList<string> LibraryFolders(IReadOnlySet<Guid> libraries) =>
        Folders.Where(f => LibrariesOf.GetValueOrDefault(f, [OptimizeTestData.Movies]).Any(libraries.Contains)).ToList();

    public string? PathOf(Guid itemId) => Titles.GetValueOrDefault(itemId);

    public long? SizeOf(string path)
    {
        DuringSizeOf?.Invoke();
        return Sizes.TryGetValue(path, out var size) ? size : null;
    }

    public bool AnyonePlaying() => Playing;

    public void FileChanged(string path) => Changed.Add(path);
}

/// <summary>
/// Stands in for FFmpeg and ffprobe: an "encode" writes a file of the size the test chooses, and a "probe" answers with
/// the JSON the test chooses. No media is read or written.
/// </summary>
internal sealed class FakeTools : IOptimizeTools
{
    public const string Ffmpeg = "ffmpeg-fake";
    public const string Ffprobe = "ffprobe-fake";

    public List<IReadOnlyList<string>> Calls { get; } = [];

    /// <summary>The encoder each encode was asked for, in order.</summary>
    public List<string> Encodes { get; } = [];

    /// <summary>All each encode was asked for, in order.</summary>
    public List<string> EncodeArguments { get; } = [];

    /// <summary>The bytes an encode of a source writes; null writes no file at all.</summary>
    public Func<string, int?> WorkSize { get; set; } = _ => 400;

    public Func<string, bool> EncoderWorks { get; set; } = _ => true;

    /// <summary>Whether FFmpeg, asked for an encoder, starts at all (as opposed to starting and turning the file down).</summary>
    public Func<string, bool> EncoderStarts { get; set; } = _ => true;

    /// <summary>Whether an encode with an encoder hangs and is stopped for it.</summary>
    public Func<string, bool> EncoderHangs { get; set; } = _ => false;

    public string? SourceJson { get; set; } = Json("h264");

    /// <summary>What ffprobe says of the new file; null when it can't read it.</summary>
    public string? OutputJson { get; set; } = Json("hevc", marked: true);

    public int DecodeErrors { get; set; }

    public bool DecodeCompletes { get; set; } = true;

    public bool HardwareTestPasses { get; set; } = true;

    /// <summary>What x265 says of itself in a test encode, at warning level.</summary>
    public string X265Says { get; set; } = string.Empty;

    public bool X265TestPasses { get; set; } = true;

    /// <summary>What an encode reports as it goes.</summary>
    public IReadOnlyList<string> Reports { get; set; } = ["out_time_us=60000000", "progress=continue", "out_time_us=120000000", "progress=end"];

    /// <summary>What an encode exits with once it has written its file; 0 is success.</summary>
    public int EncodeExit { get; set; }

    /// <summary>How many video frames the decode check counts; null when it doesn't say.</summary>
    public long? DecodeFrames { get; set; } = 2880;

    /// <summary>How many video packets ffprobe counts in a source; null when it can't say.</summary>
    public long? SourcePackets { get; set; } = 2880;

    /// <summary>Whether the packet count never starts (as opposed to running and giving no count).</summary>
    public bool CountNeverStarts { get; set; }

    /// <summary>What an encode that ends on <see cref="EncodeExit"/> prints.</summary>
    public string EncodeErrors { get; set; } = "Error while decoding stream #0:0";

    /// <summary>Whether the packet count gives its number having met errors on the way.</summary>
    public bool CountMeetsErrors { get; set; }

    /// <summary>Whether ffprobe on a source never starts (as opposed to reading it and finding nothing).</summary>
    public bool ProbeNeverStarts { get; set; }

    /// <summary>Whether ffprobe on the new file never starts.</summary>
    public bool OutputProbeNeverStarts { get; set; }

    /// <summary>Whether the decode check hangs and is stopped for it.</summary>
    public bool DecodeStalls { get; set; }

    /// <summary>Which tool the system kills part-way, as it does for memory: "probe" (of a source), "output probe",
    /// "count" or "decode"; null for none.</summary>
    public string? Killed { get; set; }

    /// <summary>Whether the original's pictures carry closed captions; null when ffprobe reads none of them.</summary>
    public bool? SourceCaptions { get; set; } = false;

    /// <summary>Whether an encoder keeps the closed captions it's given.</summary>
    public Func<string, bool> KeepsCaptions { get; set; } = _ => true;

    /// <summary>Gets the stretches of the original that show no picture at all, by their place among them.</summary>
    public HashSet<int> EmptyStretches { get; } = [];

    /// <summary>Whether the captions a file has are all outside the stretches looked at.</summary>
    public bool CaptionsOutsideStretches { get; set; }

    /// <summary>Where reading a whole file for closed captions breaks off, in seconds, ending well all the same.</summary>
    public double? WholeLookEndsAt { get; set; }

    /// <summary>How many looks for closed captions were stopped before their end.</summary>
    public int LooksStopped { get; private set; }

    /// <summary>Runs as a picture is printed in a look for closed captions, told whether it's the original's.</summary>
    public Action<bool>? DuringCaptionLook { get; set; }

    /// <summary>Whether the look for closed captions never starts: "source", "output", or null for neither.</summary>
    public string? CaptionLookNeverStarts { get; set; }

    /// <summary>Runs once the encode has written its file, before it reports progress.</summary>
    public Action? DuringEncode { get; set; }

    /// <summary>Runs as the decode check starts.</summary>
    public Action? DuringDecode { get; set; }

    public static string Json(string codec, double seconds = 120, int width = 1920, int height = 1080, bool marked = false, string audio = "aac", string subtitle = "subrip", string rate = "0/0") =>
        "{\"streams\":["
        + $"{{\"codec_type\":\"video\",\"codec_name\":\"{codec}\",\"width\":{width},\"height\":{height},\"duration\":\"{seconds.ToString(CultureInfo.InvariantCulture)}\",\"pix_fmt\":\"yuv420p\",\"avg_frame_rate\":\"{rate}\"}},"
        + $"{{\"codec_type\":\"audio\",\"codec_name\":\"{audio}\"}},"
        + $"{{\"codec_type\":\"subtitle\",\"codec_name\":\"{subtitle}\"}}],"
        + $"\"format\":{{\"duration\":\"{seconds.ToString(CultureInfo.InvariantCulture)}\""
        + (marked ? ",\"tags\":{\"LUMEN_OPTIMIZED\":\"hevc\"}" : string.Empty)
        + "}}";

    public async Task<ToolResult> RunAsync(string program, IReadOnlyList<string> arguments, Action<string>? onOutput, TimeSpan quietLimit, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var args = arguments.ToList();
        lock (Calls)
        {
            Calls.Add(args);
        }

        if (program == Ffprobe && args.Contains("-count_packets"))
        {
            if (CountNeverStarts)
            {
                return new ToolResult(ToolResult.NotRun, string.Empty, "ffprobe couldn't be started", 0, false);
            }

            if (Killed == "count")
            {
                return KilledResult();
            }

            return SourcePackets is { } packets
                ? new ToolResult(0, $"{{\"streams\":[{{\"nb_read_packets\":\"{packets.ToString(CultureInfo.InvariantCulture)}\"}}]}}", CountMeetsErrors ? "Error reading packet" : string.Empty, CountMeetsErrors ? 1 : 0, false)
                : new ToolResult(1, string.Empty, "Invalid data found when processing input", 1, false);
        }

        if (program == Ffprobe && args.Contains("-show_frames"))
        {
            var made = args[^1].Contains(OptimizePaths.HiddenFolder, StringComparison.Ordinal);
            if (CaptionLookNeverStarts == (made ? "output" : "source"))
            {
                return new ToolResult(ToolResult.NotRun, string.Empty, "ffprobe couldn't be started", 0, false);
            }

            if ((made ? KeepsCaptions(Encodes[^1]) : SourceCaptions) is not { } has)
            {
                return new ToolResult(0, string.Empty, string.Empty, 0, false);
            }

            if (!args.Contains("-read_intervals"))
            {
                Picture(null, false);
                Picture(WholeLookEndsAt ?? 119.96, has && WholeLookEndsAt is null);
                Picture(null, false);
                Stopped();
                return new ToolResult(0, string.Empty, string.Empty, 0, false);
            }

            // A picture a little before each stretch too, as real reading gives: always with captions, never counted.
            var stretches = args[args.IndexOf("-read_intervals") + 1].Split(',').Select(s => double.Parse(s.Split('%')[0], CultureInfo.InvariantCulture)).ToList();
            for (var i = 0; i < stretches.Count; i++)
            {
                Picture(stretches[i] - 1, true);
                if (made || !EmptyStretches.Contains(i))
                {
                    Picture(stretches[i], has && !CaptionsOutsideStretches);
                }
            }

            Stopped();
            return new ToolResult(0, string.Empty, string.Empty, 0, false);

            void Stopped()
            {
                LooksStopped += cancellationToken.IsCancellationRequested ? 1 : 0;
                cancellationToken.ThrowIfCancellationRequested();
            }

            void Picture(double? at, bool captions)
            {
                DuringCaptionLook?.Invoke(!made);
                onOutput!($"frame|best_effort_timestamp_time={at?.ToString(CultureInfo.InvariantCulture) ?? "N/A"}|side_datum/x:side_data_type={(captions ? "ATSC A53 Part 4 Closed Captions" : "H.26[45] User Data Unregistered SEI message")}");
            }
        }

        if (program == Ffprobe)
        {
            var ofWork = args[^1].Contains(OptimizePaths.HiddenFolder, StringComparison.Ordinal);
            if (ofWork ? OutputProbeNeverStarts : ProbeNeverStarts)
            {
                return new ToolResult(ToolResult.NotRun, string.Empty, "ffprobe couldn't be started", 0, false);
            }

            if (Killed == (ofWork ? "output probe" : "probe"))
            {
                return KilledResult();
            }

            var json = ofWork ? OutputJson : SourceJson;
            return json is null ? new ToolResult(1, string.Empty, "Invalid data found when processing input", 1, false) : new ToolResult(0, json, string.Empty, 0, false);
        }

        if (args.Contains("lavfi") && args.Contains("libx265"))
        {
            var says = args[args.IndexOf("-v") + 1] == "warning" ? X265Says : string.Empty;
            return new ToolResult(X265TestPasses ? 0 : 1, string.Empty, says, says.Length > 0 ? 1 : 0, false);
        }

        if (args.Contains("lavfi"))
        {
            return HardwareTestPasses ? new ToolResult(0, string.Empty, string.Empty, 0, false) : new ToolResult(1, string.Empty, "No capable devices found", 1, false);
        }

        if (args.Contains("-max_interleave_delta"))
        {
            DuringDecode?.Invoke();
            if (DecodeStalls)
            {
                return new ToolResult(ToolResult.NotRun, string.Empty, string.Empty, 0, true);
            }

            if (Killed == "decode")
            {
                return KilledResult();
            }

            if (DecodeFrames is { } frames)
            {
                onOutput?.Invoke($"frame={frames.ToString(CultureInfo.InvariantCulture)}");
            }

            onOutput?.Invoke("out_time_us=120000000");
            onOutput?.Invoke("progress=end");
            return DecodeCompletes
                ? new ToolResult(0, string.Empty, DecodeErrors > 0 ? "corrupt frame" : string.Empty, DecodeErrors, false)
                : new ToolResult(1, string.Empty, "Conversion failed!", 1, false);
        }

        var encoder = args[args.FindIndex(a => a.StartsWith("-c:v:", StringComparison.Ordinal)) + 1];
        Encodes.Add(encoder);
        EncodeArguments.Add(string.Join(' ', args));
        if (!EncoderStarts(encoder))
        {
            return new ToolResult(ToolResult.NotRun, string.Empty, "ffmpeg couldn't be started: No such file or directory", 0, false);
        }

        if (EncoderHangs(encoder))
        {
            return new ToolResult(ToolResult.NotRun, string.Empty, string.Empty, 0, true);
        }

        if (!EncoderWorks(encoder))
        {
            return new ToolResult(1, string.Empty, "noise\nError while opening encoder for output stream #0:0", 2, false);
        }

        if (WorkSize(args[args.IndexOf("-i") + 1]) is { } size)
        {
            TempLibrary.Write(args[^1], size, (byte)'N');
        }

        DuringEncode?.Invoke();
        foreach (var line in Reports)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onOutput?.Invoke(line);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return EncodeExit == 0
            ? new ToolResult(0, string.Empty, string.Empty, 0, false)
            : new ToolResult(EncodeExit, string.Empty, EncodeErrors, EncodeErrors.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, false);
    }

    private static ToolResult KilledResult() => new(ToolResult.KilledExit, string.Empty, "frame= 1200 fps= 24", 1, false);
}

/// <summary>The real journal, with every save listed in order and a way to make a save fail.</summary>
internal sealed class RecordingJournal : IOptimizeJournal
{
    private readonly OptimizeJournal _inner;

    public RecordingJournal(string path)
    {
        _inner = new OptimizeJournal(path, new ListLogger<OptimizeJournal>());
    }

    public List<OptimizeRecord> Saves { get; } = [];

    public Func<OptimizeRecord, bool>? Fails { get; set; }

    /// <summary>Gets or sets a value indicating whether a write that fails does so as one the folder refuses, not a full disk.</summary>
    public bool Refused { get; set; }

    public bool Unusable { get; set; }

    public bool Usable => !Unusable && _inner.Usable;

    /// <summary>Gets or sets what's done first when a record is looked up, as when the history is being written just then.</summary>
    public Action? Finding { get; set; }

    public IReadOnlyList<OptimizeRecord> All() => _inner.All();

    public OptimizeRecord? Find(string id)
    {
        Finding?.Invoke();
        return _inner.Find(id);
    }

    public Func<StorageFile, OptimizeSkip> History(string codec, string quality, DateTimeOffset? now = null) => _inner.History(codec, quality, now);

    public void Save(OptimizeRecord record)
    {
        if (Fails?.Invoke(record) == true)
        {
            throw Refused ? new UnauthorizedAccessException("Access is denied.") : new IOException("The disk is full.");
        }

        _inner.Save(record);
        Saves.Add(record);
    }

    public void SaveAll(IReadOnlyList<OptimizeRecord> records)
    {
        if (records.Any(r => Fails?.Invoke(r) == true))
        {
            throw Refused ? new UnauthorizedAccessException("Access is denied.") : new IOException("The disk is full.");
        }

        _inner.SaveAll(records);
        Saves.AddRange(records);
    }
}

internal sealed class ListScanner : IStorageScanner
{
    public List<StorageFile> Files { get; } = [];

    /// <summary>Gets or sets what is done as a scan begins: a run is still going then.</summary>
    public Action? Scanning { get; set; }

    public StorageScan Scan(CancellationToken cancellationToken)
    {
        Scanning?.Invoke();
        return new(new StorageAggregator().Build(TestData.Now, 0), Files.ToList());
    }
}

/// <summary>The optimizer wired up over a temp-folder library, fake tools and a real journal file.</summary>
internal sealed class OptimizeHarness : IDisposable
{
    private readonly StorageReportService _storage;

    public OptimizeHarness()
    {
        Host.Folders.Add(Library.Root);
        Activity = new OptimizeActivity(Time);
        Journal = new RecordingJournal(Path.Combine(Library.Base, "data", "optimize.json"));
        Runner = new OptimizeRunner(Host, Tools, Journal, Time, new ListLogger<OptimizeRunner>()) { DiskSpace = _ => null };
        _storage = new StorageReportService(Scanner, Time, new ListLogger<StorageReportService>());
        var config = Substitute.For<ILumenConfigStore>();
        config.Current.Returns(_ => Config);
        ConfigStore = config;
        Service = new OptimizeService(config, _storage, Journal, Host, Tools, Runner, Activity, Time, new ListLogger<OptimizeService>()) { MinSize = 0 };
        Compare = new OptimizeCompare(Journal, Host, Tools, Substitute.For<IApplicationPaths>(), Time, new ListLogger<OptimizeCompare>());
    }

    public static EncoderChoice Software { get; } = new(new OptimizeEncoder("libx265"), null, null);

    public TempLibrary Library { get; } = new();

    public FakeHost Host { get; } = new();

    public FakeTools Tools { get; } = new();

    public FakeTimeProvider Time { get; } = new(TestData.Now);

    public ListScanner Scanner { get; } = new();

    public OptimizeActivity Activity { get; }

    public PluginConfiguration Config { get; set; } = new() { OptimizeEnabled = true, OptimizeLibraries = OptimizeTestData.Chosen };

    public ILumenConfigStore ConfigStore { get; }

    public RecordingJournal Journal { get; }

    public OptimizeRunner Runner { get; }

    public StorageReportService Storage => _storage;

    public OptimizeService Service { get; }

    public OptimizeCompare Compare { get; }

    /// <summary>The optimizer as it is after Jellyfin restarts: the same files and history, nothing remembered.</summary>
    public OptimizeService Restarted() =>
        new(ConfigStore, _storage, Journal, Host, Tools, Runner, Activity, Time, new ListLogger<OptimizeService>()) { MinSize = 0 };

    /// <summary>A film on disk and in the scan: 1000 "original" bytes unless told otherwise.</summary>
    public StorageFile Film(string name = "Heat (1995)", int size = 1000, string extension = ".mkv")
    {
        var path = Library.Film(size, name, extension);

        // As dense as a 12 GB two-hour film, so the rules see a file worth optimizing, at the size it really has on disk
        // (the runner leaves alone a file whose size isn't the scan's).
        var file = OptimizeTestData.File(name, size, seconds: 7200.0 * size / (12 * OptimizeTestData.Gb), audioBitrate: null, path: path);
        Scanner.Files.Add(file);
        return file;
    }

    public void Dispose()
    {
        Compare.Dispose();
        _storage.Dispose();
        Library.Dispose();
    }
}
