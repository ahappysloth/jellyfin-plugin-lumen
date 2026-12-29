using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Lumen.Diagnostics;

/// <summary>What a device told Jellyfin about its playback, at the server's own time.</summary>
internal sealed record PlaybackEvent(DateTimeOffset At, string What, Guid ItemId, string? Session, string? Method);

/// <summary>
/// The last streams each device started and stopped, in memory. A playback problem is listed with those around it, so it
/// can be found in Jellyfin's log and among its FFmpeg logs: those go by the server's time, and rarely name the stream.
/// </summary>
public sealed class PlaybackEvents
{
    internal const string Started = "serverStarted";
    internal const string Stopped = "serverStopped";
    internal const int PerDevice = 20;
    internal const int MaxDevices = 200;

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<(Guid User, string Device), List<PlaybackEvent>> _devices = [];

    public PlaybackEvents(TimeProvider time)
    {
        _time = time;
    }

    internal void Add(string what, PlaybackProgressEventArgs args)
    {
        var userId = args.Session?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty && args.Users is { Count: > 0 } users)
        {
            userId = users[0].Id;
        }

        if (userId == Guid.Empty || string.IsNullOrEmpty(args.DeviceId))
        {
            return;
        }

        var now = _time.GetUtcNow();
        var method = args.Session?.PlayState?.PlayMethod?.ToString();
        var entry = new PlaybackEvent(now, what, args.Item?.Id ?? Guid.Empty, PlaybackProblems.ShortSession(args.PlaySessionId), method);
        lock (_lock)
        {
            if (!_devices.TryGetValue((userId, args.DeviceId), out var events))
            {
                if (_devices.Count >= MaxDevices)
                {
                    _devices.Remove(_devices.MinBy(d => d.Value[^1].At).Key);
                }

                _devices[(userId, args.DeviceId)] = events = [];
            }

            events.Add(entry);
            if (events.Count > PerDevice)
            {
                events.RemoveAt(0);
            }
        }
    }

    /// <summary>What this user's device started and stopped lately, oldest first.</summary>
    internal IReadOnlyList<PlaybackEvent> Of(Guid userId, string? deviceId)
    {
        lock (_lock)
        {
            return deviceId is not null && _devices.TryGetValue((userId, deviceId), out var events) ? events.ToList() : [];
        }
    }
}

/// <summary>Jellyfin tells it of every playback that starts and stops.</summary>
public sealed class PlaybackEventsConsumer : IEventConsumer<PlaybackStartEventArgs>, IEventConsumer<PlaybackStopEventArgs>
{
    private readonly PlaybackEvents _events;

    public PlaybackEventsConsumer(PlaybackEvents events)
    {
        _events = events;
    }

    public Task OnEvent(PlaybackStartEventArgs eventArgs)
    {
        _events.Add(PlaybackEvents.Started, eventArgs);
        return Task.CompletedTask;
    }

    public Task OnEvent(PlaybackStopEventArgs eventArgs)
    {
        _events.Add(PlaybackEvents.Stopped, eventArgs);
        return Task.CompletedTask;
    }
}
