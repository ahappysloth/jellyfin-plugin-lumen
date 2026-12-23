using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>
/// The optimizer as one of Jellyfin's scheduled tasks, so it runs at night, shows on the dashboard with everything else
/// that runs there, and is stopped the way they are. It does nothing until the optimizer is turned on in Lumen's
/// settings. Jellyfin finds the class by its interface: it isn't registered anywhere.
/// </summary>
public sealed class OptimizeTask : IScheduledTask
{
    private readonly OptimizeService _service;

    public OptimizeTask(OptimizeService service)
    {
        _service = service;
    }

    public string Name => "Optimize library";

    public string Key => "LumenOptimize";

    public string Description => "Re-encodes video files that would be much smaller in the format chosen in Lumen's settings, checks each new file and keeps the original. Optimizes nothing unless it's turned on there.";

    public string Category => "Lumen";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => _service.RunAsync(progress, cancellationToken);

    /// <summary>Nightly, and never into the next evening: a run that hasn't finished by then picks up the next night.</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(2).Ticks,
            MaxRuntimeTicks = TimeSpan.FromHours(6).Ticks,
        },
    ];
}
