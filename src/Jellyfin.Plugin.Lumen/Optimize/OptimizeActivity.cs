namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What the optimizer is doing right now.</summary>
/// <param name="Running">Whether a run is under way.</param>
/// <param name="Paused">Whether it's waiting for playback to end before the next file.</param>
/// <param name="Current">The file being optimized.</param>
/// <param name="Percent">How far through that file, 0–100.</param>
/// <param name="Done">Files finished this run.</param>
/// <param name="Total">Files this run set out to do.</param>
/// <param name="Message">How the last run ended, when there's something to say; during a run, what it's waiting for
/// before its first file.</param>
/// <param name="SecondsLeft">About how long that file still has, at the pace it's going; null when that can't be said yet.</param>
public sealed record OptimizeActivitySnapshot(bool Running, bool Paused, string? Current, double? Percent, int Done, int Total, string? Message, double? SecondsLeft = null);

/// <summary>The optimizer's progress, written by the run and read by the settings page.</summary>
public sealed class OptimizeActivity
{
    /// <summary>How much of a file's bar the encode takes; checking the new file takes the rest.</summary>
    public const double EncodeShare = 85;

    // A pace read off less than this is mostly the encoder starting up, and says hours for a file that takes minutes.
    private const double LeastGain = 1;
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private OptimizeActivitySnapshot _now = new(false, false, null, null, 0, 0, null);

    // The encode and the check go at very different paces, so each is timed on its own: when the stage the file is in
    // began, and how far along the bar was then.
    private long _stageStarted;
    private double _stageFrom;
    private bool _checking;

    public OptimizeActivity(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public OptimizeActivitySnapshot Snapshot()
    {
        lock (_lock)
        {
            return _now with { SecondsLeft = Left() };
        }
    }

    /// <summary>Marks a run as started; false when one already is.</summary>
    public bool TryBegin()
    {
        lock (_lock)
        {
            if (_now.Running)
            {
                return false;
            }

            _now = new(true, false, null, null, 0, 0, null);
            return true;
        }
    }

    /// <summary>What the run is waiting for before its first file; null once it isn't.</summary>
    public void Waiting(string? message) => Set(n => n with { Message = message });

    public void Total(int total) => Set(n => n with { Total = total });

    public void File(string name)
    {
        lock (_lock)
        {
            _now = _now with { Current = name, Percent = 0, Paused = false };
            Stage(0, checking: false);
        }
    }

    public void Progress(double percent)
    {
        lock (_lock)
        {
            var to = Math.Clamp(percent, 0, 100);
            var checking = to > EncodeShare;

            // Back down the bar is another encoder starting the file over. Nothing done yet is one starting, or still
            // getting going, and none of that wait is its pace: a first encoder that hung would otherwise be counted
            // against the one that took over.
            if (checking != _checking || to < _now.Percent || to <= 0)
            {
                Stage(to, checking);
            }

            _now = _now with { Percent = to };
        }
    }

    public void Paused(bool paused) => Set(n => n.Paused == paused ? n : n with { Paused = paused });

    public void FileDone() => Set(n => n with { Done = n.Done + 1, Current = null, Percent = null });

    public void End(string? message) => Set(n => n with { Running = false, Paused = false, Current = null, Percent = null, Message = message });

    private void Stage(double from, bool checking)
    {
        _stageStarted = _time.GetTimestamp();
        _stageFrom = from;
        _checking = checking;
    }

    // The time the stage has taken so far, stretched over what's left of it. During the encode that leaves out the
    // check, which is short beside it. With the encode done there's nothing to go by until the check gets moving: the
    // new file is read and the original's frames counted first, with no progress to time, and "no time left" would be
    // said all through it.
    private double? Left()
    {
        if (!_now.Running || _now.Paused || _now.Current is null || _now.Percent is not { } percent)
        {
            return null;
        }

        var gained = percent - _stageFrom;
        var taken = _time.GetElapsedTime(_stageStarted);
        if (gained < LeastGain || taken < Settle)
        {
            return null;
        }

        var end = _checking ? 100 : EncodeShare;
        if (percent >= end && !_checking)
        {
            return null;
        }

        return Math.Round(taken.TotalSeconds * Math.Max(0, end - percent) / gained);
    }

    private void Set(Func<OptimizeActivitySnapshot, OptimizeActivitySnapshot> change)
    {
        lock (_lock)
        {
            _now = change(_now);
        }
    }
}
