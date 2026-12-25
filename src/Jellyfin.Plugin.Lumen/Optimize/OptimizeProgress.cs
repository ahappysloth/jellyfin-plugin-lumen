using System.Globalization;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>
/// Reads how far FFmpeg has got from its <c>-progress</c> output: newline-delimited <c>key=value</c> blocks, each ended
/// by <c>progress=continue</c> or <c>progress=end</c>. A position is returned only at a block's end, and the block's
/// fields are then forgotten, so half a block never reuses the last one's numbers. Unknown keys and malformed values are
/// ignored.
/// <para>Adapted from Optimisarr's <c>FfmpegProgressProtocolParser</c> (GPL-3.0; see LICENSES/optimisarr.txt), reduced
/// to the position and the count of video frames.</para>
/// </summary>
public sealed class OptimizeProgress
{
    // Past the expected total by more than rounding explains, the total was wrong.
    private const double Overrun = 1.02;

    private double? _timestamp;
    private double? _microseconds;
    private long? _frame;
    private bool _ended;
    private double _furthest;
    private bool _totalWrong;

    /// <summary>Gets the video frames written so far, as of the last whole block; null before FFmpeg has said.</summary>
    public long? Frames { get; private set; }

    /// <summary>
    /// How much of an encode is done, 0 to 1, at the end of a block; null for any other line, and when there's
    /// nothing to go by.
    /// <para>FFmpeg's position is that of the stream furthest behind, so a cover, or a subtitle track with nothing to
    /// say for a while, holds it back or leaves it out altogether. The count of frames is the first video stream's
    /// alone: the film's, unless a cover comes before it, and then neither number moves. Whichever is further along is
    /// taken, and it never goes back, except once: frames running past their expected total show that the file
    /// understates its frame rate, and from there the position is all there is to go by.</para>
    /// </summary>
    /// <param name="line">The line FFmpeg printed.</param>
    /// <param name="seconds">How long the file runs, when known.</param>
    /// <param name="frames">About how many frames of video it has, when known.</param>
    public double? ReadShare(string line, double? seconds, double? frames)
    {
        var at = Read(line);
        if (!_ended)
        {
            return null;
        }

        double? byTime = seconds > 0 ? at / seconds : null;
        double? byFrames = frames > 0 && !_totalWrong ? Frames / frames : null;
        if (byFrames > Overrun && byTime is not null)
        {
            _totalWrong = true;
            _furthest = 0;
            byFrames = null;
        }

        if (byTime is null && byFrames is null)
        {
            return null;
        }

        _furthest = Math.Clamp(Math.Max(byTime ?? 0, byFrames ?? 0), _furthest, 1);
        return _furthest;
    }

    /// <summary>The seconds of output written so far, at the end of a block; null for any other line.</summary>
    public double? Read(string line)
    {
        _ended = false;
        var separator = line.IndexOf('=', StringComparison.Ordinal);
        if (separator < 0)
        {
            return null;
        }

        var key = line[..separator].Trim();
        var value = line[(separator + 1)..].Trim();
        switch (key)
        {
            case "out_time":
                _timestamp = Timestamp(value);
                break;
            case "out_time_us":
            case "out_time_ms":
                // Both are microseconds, whatever the older key's name says.
                _microseconds = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var us) && double.IsFinite(us) && us >= 0
                    ? us / 1_000_000
                    : null;
                break;
            case "frame":
                _frame = long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frame) && frame >= 0 ? frame : null;
                break;
            case "progress" when value is "continue" or "end":
                var seconds = _timestamp ?? _microseconds;
                Frames = _frame ?? Frames;
                _timestamp = null;
                _microseconds = null;
                _frame = null;
                _ended = true;
                return seconds;
        }

        return null;
    }

    private static double? Timestamp(string value)
    {
        var parts = value.Split(':');
        return parts.Length == 3
            && double.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            && double.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && hours >= 0 && minutes is >= 0 and < 60 && seconds is >= 0 and < 60
            ? (hours * 3600) + (minutes * 60) + seconds
            : null;
    }
}
