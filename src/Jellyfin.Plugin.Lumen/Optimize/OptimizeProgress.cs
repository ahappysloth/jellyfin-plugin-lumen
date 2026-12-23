using System.Globalization;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>
/// Reads how far FFmpeg has got from its <c>-progress</c> output: newline-delimited <c>key=value</c> blocks, each ended
/// by <c>progress=continue</c> or <c>progress=end</c>. A position is returned only at a block's end, and the block's
/// fields are then forgotten, so half a block never reuses the last one's numbers. Unknown keys and malformed values are
/// ignored.
/// <para>Adapted from Optimisarr's <c>FfmpegProgressProtocolParser</c> (GPL-3.0; see LICENSES/optimisarr.txt), reduced
/// to the position, which is all Lumen shows, and the count of video frames, which it checks.</para>
/// </summary>
public sealed class OptimizeProgress
{
    private double? _timestamp;
    private double? _microseconds;
    private long? _frame;

    /// <summary>Gets the video frames written so far, as of the last whole block; null before FFmpeg has said.</summary>
    public long? Frames { get; private set; }

    /// <summary>The seconds of output written so far, at the end of a block; null for any other line.</summary>
    public double? Read(string line)
    {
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
