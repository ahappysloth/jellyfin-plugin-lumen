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
        _runner = new OptimizeRunner(_host, _tools, _journal, new FakeTimeProvider(TestData.Now), new ListLogger<OptimizeRunner>()) { DiskSpace = _ => null };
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

    [Theory]
    [InlineData("libx265")]
    [InlineData("hevc_videotoolbox")] // Loses them, and has no option to keep them: the processor makes the file. On a Mac only.
    public async Task ClosedCaptionsInsideTheVideo_AreStillThereAfterwards(string encoder)
    {
        if (await Clip(".mkv", "-qp", "0", "-bf", "0") is not { } film)
        {
            return;
        }

        var first = new OptimizeEncoder(encoder);
        if (encoder != "libx265" && !(await _tools.RunAsync(Ffmpeg!, OptimizeEncoders.ProbeCommand(first), null, Limit, CancellationToken.None)).Ok)
        {
            return;
        }

        Assert.False(await Look(film.Path!));

        // The clip again, with a caption message put before each picture, as a TV recording has it.
        var bare = Path.Combine(_library.Base, "bare.h264");
        var captioned = Path.Combine(_library.Base, "captioned.h264");
        await Make("-i", film.Path!, "-map", "0:v", "-c", "copy", "-bsf:v", "h264_mp4toannexb", bare);
        await File.WriteAllBytesAsync(captioned, WithCaptions(await File.ReadAllBytesAsync(bare)));
        await Make("-r", "25", "-i", captioned, "-i", film.Path!, "-map", "0:v", "-map", "1:a", "-c", "copy", film.Path! + ".mkv");
        File.Move(film.Path! + ".mkv", film.Path!, true);
        film = film with { Size = new FileInfo(film.Path!).Length };
        var before = await Captions(film.Path!);
        Assert.True(before > 0, "The test clip has no captions.");
        Assert.True(await Look(film.Path!));

        var choice = encoder == "libx265" ? OptimizeHarness.Software : new EncoderChoice(first, new OptimizeEncoder("libx265"), null);
        var outcome = await _runner.RunAsync(film, TempLibrary.InLibrary, choice, _ => { }, CancellationToken.None);

        Assert.True(outcome.Record!.State == OptimizeState.Done, outcome.Record.Reason);
        Assert.Equal("libx265", outcome.Record.Encoder);
        Assert.Equal(before, await Captions(film.Path!));

        async Task<bool?> Look(string path)
        {
            var reader = await Stretches(path);
            return reader.Found ? true : reader.Complete ? false : null;
        }

        async Task<int> Captions(string path)
        {
            var frames = await _tools.RunAsync(Ffprobe!, ["-v", "error", "-select_streams", "v", "-show_frames", "-show_entries", "frame_side_data=side_data_type", path], null, Limit, CancellationToken.None);
            return frames.Output.Split('\n').Count(l => l.Contains("Closed Captions", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(".avi", "2")] // H.264 in it has no times of its own.
    [InlineData(".ts", "0")] // Ten seconds from one whole picture to the next, longer than any stretch looked at.
    public async Task ClosedCaptionsAreSeen_InEveryStretchOfARecordingThatIsHardToStartInTheMiddleOf(string extension, string bFrames)
    {
        if (await Clip(".mkv", "-qp", "0") is null)
        {
            return;
        }

        var bare = Path.Combine(_library.Base, "bare.h264");
        await Make("-f", "lavfi", "-i", "testsrc2=s=160x120:r=25:d=60", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-bf", bFrames, "-g", "250", "-keyint_min", "250", "-sc_threshold", "0", bare);
        var captioned = Path.Combine(_library.Base, "captioned.h264");
        await File.WriteAllBytesAsync(captioned, WithCaptions(await File.ReadAllBytesAsync(bare)));
        foreach (var (stream, captions) in new[] { (bare, false), (captioned, true) })
        {
            var film = Path.Combine(_library.Base, "recording" + extension);
            await Make("-fflags", "+genpts", "-r", "25", "-i", stream, "-c", "copy", film);

            var look = await Stretches(film);

            Assert.Equal((captions, true), (look.Found, look.Complete));
        }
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

    /// <summary>This machine's FFmpeg and ffprobe; null when it hasn't both, or an FFmpeg that can't make the clips or run
    /// the rest: that's this machine, not a failure.</summary>
    internal static async Task<(string Ffmpeg, string Ffprobe)?> FindAsync(OptimizeTools tools)
    {
        if (Ffmpeg is null || Ffprobe is null)
        {
            return null;
        }

        var encoders = await tools.RunAsync(Ffmpeg, ["-hide_banner", "-encoders"], null, Limit, CancellationToken.None);
        return encoders.Ok && Needed.All(e => encoders.Output.Contains(e, StringComparison.Ordinal)) ? (Ffmpeg, Ffprobe) : null;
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
    /// <summary>An H.264 stream with an ATSC A/53 caption message ahead of the first slice of every picture.</summary>
    private static byte[] WithCaptions(byte[] stream)
    {
        // SEI, registered user data, its length; then country and provider, "GA94", caption data of one pair ("HI",
        // each with its parity bit), the marker byte, and the end of the SEI.
        byte[] message = [0, 0, 0, 1, 6, 4, 14, 0xB5, 0, 0x31, 0x47, 0x41, 0x39, 0x34, 3, 0x41, 0xFF, 0xFC, 0xC8, 0x49, 0xFF, 0x80];
        var made = new List<byte>(stream.Length * 2);
        for (var i = 0; i < stream.Length; i++)
        {
            // A slice (type 1 or 5) whose first bit is set begins at the picture's first block.
            if (i + 4 < stream.Length && stream[i] == 0 && stream[i + 1] == 0 && stream[i + 2] == 1 && (stream[i + 3] & 31) is 1 or 5 && (stream[i + 4] & 0x80) != 0)
            {
                made.AddRange(message);
            }

            made.Add(stream[i]);
        }

        return [.. made];
    }

    private async Task Make(params string[] args)
    {
        var made = await _tools.RunAsync(Ffmpeg!, ["-hide_banner", "-nostdin", "-y", "-v", "error", .. args], null, Limit, CancellationToken.None);
        Assert.True(made.Ok, $"FFmpeg couldn't make the clip: {made.LastError}");
    }

    /// <summary>What a look at a file's stretches alone shows, as the runner first makes it.</summary>
    private async Task<OptimizeCaptions> Stretches(string path)
    {
        var facts = OptimizeProbe.Parse((await _tools.RunAsync(Ffprobe!, OptimizeCommand.Probe(path), null, Limit, CancellationToken.None)).Output)!;
        var stretches = OptimizeCommand.CaptionStretches(facts, facts.StartSeconds);
        var look = new OptimizeCaptions(stretches);
        Assert.True((await _tools.RunAsync(Ffprobe!, OptimizeCommand.LookForCaptions(path, facts.VideoOrdinal, stretches), look.Read, Limit, CancellationToken.None)).Ok);
        return look;
    }

    private async Task<StorageFile?> Clip(string extension, params string[] quality)
    {
        if (await FindAsync(_tools) is null)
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
        var made = await _tools.RunAsync(Ffmpeg!, args, null, Limit, CancellationToken.None);
        Assert.True(made.Ok && File.Exists(path), $"FFmpeg couldn't make the test clip: {made.LastError}");
        return OptimizeTestData.File("Test Pattern (2026)", new FileInfo(path).Length, width: 320, height: 240, seconds: 2, path: path);
    }
}
