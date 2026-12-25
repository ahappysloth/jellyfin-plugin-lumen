using System.Security.Cryptography;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>
/// The whole pipeline with a real FFmpeg, on a two-second test pattern it generates itself in a temp folder. Skipped
/// (passes without running) on a machine with no ffmpeg and ffprobe on its PATH, or without the encoders it needs.
/// With those in place a clip that can't be made is a failure, not a skip.
/// </summary>
public sealed class OptimizeFfmpegTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);
    private static readonly string? Ffmpeg = OnPath("ffmpeg");
    private static readonly string? Ffprobe = OnPath("ffprobe");
    private static readonly string[] Needed = ["libx264", "libx265", " aac "];

    private readonly TempLibrary _library = new();
    private readonly OptimizeTools _tools = new();
    private readonly FakeHost _host = new() { FfmpegPath = Ffmpeg, FfprobePath = Ffprobe };
    private readonly RecordingJournal _journal;
    private readonly OptimizeRunner _runner;

    public OptimizeFfmpegTests()
    {
        _host.Folders.Add(_library.Root);
        _journal = new RecordingJournal(Path.Combine(_library.Base, "data", "optimize.json"));
        _runner = new OptimizeRunner(_host, _tools, _journal, new FakeTimeProvider(TestData.Now), new ListLogger<OptimizeRunner>());
    }

    public void Dispose() => _library.Dispose();

    [Fact]
    public async Task AProgramTheSystemKills_IsToldApart_FromOneThatFailedOnItsOwn()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // A real process that's killed the way the system kills one for memory, and one that just exits badly.
        var killed = await _tools.RunAsync("/bin/sh", ["-c", "kill -KILL $$"], null, Limit, CancellationToken.None);
        var failed = await _tools.RunAsync("/bin/sh", ["-c", "exit 1"], null, Limit, CancellationToken.None);

        Assert.Equal((ToolResult.KilledExit, true, true), (killed.ExitCode, killed.Killed, killed.Unrun));
        Assert.Equal((1, false, false), (failed.ExitCode, failed.Killed, failed.Unrun));

        // Asked to stop, as a service manager asks everything it runs when Jellyfin is restarted: ffprobe just ends,
        // and FFmpeg leaves with a number of its own, saying nothing. With an error to show for it, that same number
        // is FFmpeg's word on the file.
        var stopped = await _tools.RunAsync("/bin/sh", ["-c", "kill -TERM $$"], null, Limit, CancellationToken.None);
        var ffmpegStopped = await _tools.RunAsync("/bin/sh", ["-c", "exit 255"], null, Limit, CancellationToken.None);
        var refused = await _tools.RunAsync("/bin/sh", ["-c", "echo Operation not permitted >&2; exit 255"], null, Limit, CancellationToken.None);

        Assert.Equal((ToolResult.StoppedExit, true, true), (stopped.ExitCode, stopped.Killed, stopped.Unrun));
        Assert.Equal((ToolResult.FfmpegStoppedExit, true, true), (ffmpegStopped.ExitCode, ffmpegStopped.Killed, ffmpegStopped.Unrun));
        Assert.Equal((ToolResult.FfmpegStoppedExit, false, false), (refused.ExitCode, refused.Killed, refused.Unrun));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARealFfmpegAskedToStop_ReadsAsStopped_NotAsRefusingTheFile(bool encode)
    {
        if (OperatingSystem.IsWindows() || await Clip(".mkv", "-qp", "0") is not { } film)
        {
            return;
        }

        // The arguments a run gives it, which say how much it prints; only the clip is played over and over, at its own
        // speed, so it's still at work when the signal comes.
        var args = (encode
            ? OptimizeCommand.Build(new OptimizeJob(film.Path!, Path.Combine(_library.Base, "out.mkv"), "hevc", new OptimizeEncoder("libx265"), 8, 0, "hevc"))
            : OptimizeCommand.DecodeCheck(film.Path!)).ToList();
        args.InsertRange(args.IndexOf("-i"), ["-stream_loop", "-1", "-re"]);

        // The signal is sent once FFmpeg says it's under way: before that it hasn't yet taken signals over.
        var stopped = await _tools.RunAsync(
            "/bin/sh",
            ["-c", "out=$1; shift; \"$0\" \"$@\" > \"$out\" & p=$!; while kill -0 $p && ! grep -qs progress=continue \"$out\"; do sleep 0.05; done; kill -TERM $p; wait $p", Ffmpeg!, Path.Combine(_library.Base, "progress"), .. args],
            null,
            Limit,
            CancellationToken.None);

        Assert.Equal((ToolResult.FfmpegStoppedExit, true, encode), (stopped.ExitCode, stopped.Killed, stopped.ErrorLines > 0));
    }

    [Theory]
    [InlineData(".mkv")]
    [InlineData(".mp4")]
    public async Task ABulkyClip_IsReencodedSmaller_Verified_Swapped_AndUndone(string extension)
    {
        // Lossless H.264: far more bits than the picture needs.
        if (await Clip(extension, "-qp", "0") is not { } film)
        {
            return;
        }

        var hash = Hash(film.Path!);
        var progress = new List<double>();

        var outcome = await _runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, progress.Add, CancellationToken.None);

        var record = outcome.Record!;
        Assert.True(record.State == OptimizeState.Done, record.Reason);
        Assert.True(record.OptimizedSize < record.SourceSize);
        Assert.Equal(record.OptimizedSize, new FileInfo(film.Path!).Length);
        Assert.Equal(hash, Hash(record.Original!));
        Assert.NotEmpty(progress);

        var probe = await _tools.RunAsync(Ffprobe!, OptimizeCommand.Probe(film.Path!), null, Limit, CancellationToken.None);
        var facts = OptimizeProbe.Parse(probe.Output)!;
        Assert.Equal("hevc", facts.VideoCodec);
        Assert.Equal((320, 240), (facts.Width, facts.Height));
        Assert.Equal(["aac"], facts.AudioCodecs);
        Assert.True(facts.Marked);

        // Marked, so a second pass leaves it alone without encoding.
        var again = await _runner.RunAsync(film with { Size = record.OptimizedSize }, TempLibrary.InLibrary, OptimizeHarness.Software, _ => { }, CancellationToken.None);
        Assert.Equal(OptimizeState.NoSaving, again.Record!.State);

        Assert.Null(OptimizeFiles.Undo(record).Problem);
        Assert.Equal(hash, Hash(film.Path!));
    }

    [Fact]
    public async Task AClipThatIsAlreadyTiny_ComesOutNoSmaller_AndIsLeftByteForByte()
    {
        // The lowest quality H.264 can be: a re-encode at a sensible quality can only be bigger.
        if (await Clip(".mkv", "-crf", "51", "-preset", "veryslow") is not { } film)
        {
            return;
        }

        var hash = Hash(film.Path!);

        var outcome = await _runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, _ => { }, CancellationToken.None);

        Assert.True(outcome.Record!.State == OptimizeState.NoSaving, outcome.Record.Reason);
        Assert.Equal(hash, Hash(film.Path!));
        Assert.False(Directory.Exists(Path.Combine(_library.Root, ".lumen", "originals")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_library.Root, ".lumen", "work")));
    }

    [Fact]
    public async Task ACancelledEncode_KillsFfmpeg_AndLeavesNoWorkFile()
    {
        if (await Clip(".mkv", "-qp", "0") is not { } film)
        {
            return;
        }

        using var cancel = new CancellationTokenSource();

        var run = _runner.RunAsync(film, TempLibrary.InLibrary, OptimizeHarness.Software, _ => cancel.Cancel(), cancel.Token);

        // A cancel is only reported once FFmpeg has exited: had it outlived the kill, this would be a stop instead.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(Assert.Single(_journal.Saves).Retry);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_library.Root, ".lumen", "work")));
        Assert.True(File.Exists(film.Path));
    }

    private static string? OnPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(folder => Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name))
        .FirstOrDefault(File.Exists);

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>A generated test pattern with a tone, as H.264 and AAC; null when this machine can't make one.</summary>
    private async Task<StorageFile?> Clip(string extension, params string[] quality)
    {
        if (Ffmpeg is null || Ffprobe is null)
        {
            return null;
        }

        // An FFmpeg without these can't make the clip or run the rest: that's this machine, not a failure.
        var encoders = await _tools.RunAsync(Ffmpeg, ["-hide_banner", "-encoders"], null, Limit, CancellationToken.None);
        if (!encoders.Ok || !Needed.All(e => encoders.Output.Contains(e, StringComparison.Ordinal)))
        {
            return null;
        }

        var path = Path.Combine(_library.Root, "Test Pattern (2026)", "Test Pattern (2026)" + extension);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string[] args =
        [
            "-hide_banner", "-nostdin", "-v", "error",
            "-f", "lavfi", "-i", "testsrc2=s=320x240:r=25:d=2",
            "-f", "lavfi", "-i", "sine=frequency=440:d=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", .. quality,
            "-c:a", "aac", "-shortest", path,
        ];
        var made = await _tools.RunAsync(Ffmpeg, args, null, Limit, CancellationToken.None);
        Assert.True(made.Ok && File.Exists(path), $"FFmpeg couldn't make the test clip: {made.LastError}");
        return OptimizeTestData.File("Test Pattern (2026)", new FileInfo(path).Length, width: 320, height: 240, seconds: 2, path: path);
    }
}
