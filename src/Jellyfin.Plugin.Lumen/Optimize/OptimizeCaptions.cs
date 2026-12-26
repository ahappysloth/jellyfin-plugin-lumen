using System.Globalization;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>
/// Reads what ffprobe prints for <see cref="OptimizeCommand.LookForCaptions"/>, a line at a time: a long recording's
/// pictures are too many lines to keep. Reading a stretch starts at the picture it can be decoded from, which differs
/// between two encodes of one film, so pictures outside the stretches aren't counted.
/// </summary>
public sealed class OptimizeCaptions
{
    private readonly IReadOnlyList<(double From, double To)>? _stretches;
    private readonly HashSet<int> _seen = [];

    /// <summary>Initializes a new instance of the <see cref="OptimizeCaptions"/> class.</summary>
    /// <param name="stretches">The parts of the file that are looked at; null for all of it.</param>
    public OptimizeCaptions(IReadOnlyList<(double From, double To)>? stretches) => _stretches = stretches;

    /// <summary>Gets a value indicating whether a picture with closed captions was seen.</summary>
    public bool Found { get; private set; }

    /// <summary>Gets a value indicating whether each part had a picture to look at. Where one had none, having found no
    /// captions says nothing about the file.</summary>
    public bool Complete => _seen.Count == (_stretches?.Count ?? 1);

    /// <summary>Gets the time of the last picture read; null when none had one. ffprobe ends well even where reading
    /// broke off part-way, so this is what shows how far it got.</summary>
    public double? Last { get; private set; }

    /// <summary>Takes one line: a picture, as <c>frame|best_effort_timestamp_time=7.48|side_datum/…:side_data_type=…</c>.</summary>
    public void Read(string line)
    {
        var parts = line.Split('|');
        if (parts[0] != "frame")
        {
            return;
        }

        const string Time = "best_effort_timestamp_time=";
        var timed = double.TryParse(parts.FirstOrDefault(p => p.StartsWith(Time, StringComparison.Ordinal))?[Time.Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var at) && double.IsFinite(at);
        if (timed && !(at <= Last))
        {
            Last = at;
        }

        var captions = parts.Any(p => p.Contains("side_data_type=", StringComparison.Ordinal) && p.Contains("Closed Captions", StringComparison.OrdinalIgnoreCase));
        if (_stretches is null)
        {
            _seen.Add(0);
            Found |= captions;
            return;
        }

        for (var i = 0; timed && i < _stretches.Count; i++)
        {
            if (at >= _stretches[i].From && at < _stretches[i].To)
            {
                _seen.Add(i);
                Found |= captions;
            }
        }
    }
}
