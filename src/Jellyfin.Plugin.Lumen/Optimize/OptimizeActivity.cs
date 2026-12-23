namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What the optimizer is doing right now.</summary>
/// <param name="Running">Whether a run is under way.</param>
/// <param name="Paused">Whether it's waiting for playback to end before the next file.</param>
/// <param name="Current">The file being optimized.</param>
/// <param name="Percent">How far through that file, 0–100.</param>
/// <param name="Done">Files finished this run.</param>
/// <param name="Total">Files this run set out to do.</param>
/// <param name="Message">How the last run ended, when there's something to say.</param>
public sealed record OptimizeActivitySnapshot(bool Running, bool Paused, string? Current, double? Percent, int Done, int Total, string? Message);

/// <summary>The optimizer's progress, written by the run and read by the settings page.</summary>
public sealed class OptimizeActivity
{
    private readonly Lock _lock = new();
    private OptimizeActivitySnapshot _now = new(false, false, null, null, 0, 0, null);

    public OptimizeActivitySnapshot Snapshot()
    {
        lock (_lock)
        {
            return _now;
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

    public void Total(int total) => Set(n => n with { Total = total });

    public void File(string name) => Set(n => n with { Current = name, Percent = 0, Paused = false });

    public void Progress(double percent) => Set(n => n with { Percent = Math.Clamp(percent, 0, 100) });

    public void Paused(bool paused) => Set(n => n.Paused == paused ? n : n with { Paused = paused });

    public void FileDone() => Set(n => n with { Done = n.Done + 1, Current = null, Percent = null });

    public void End(string? message) => Set(n => n with { Running = false, Paused = false, Current = null, Percent = null, Message = message });

    private void Set(Func<OptimizeActivitySnapshot, OptimizeActivitySnapshot> change)
    {
        lock (_lock)
        {
            _now = change(_now);
        }
    }
}
