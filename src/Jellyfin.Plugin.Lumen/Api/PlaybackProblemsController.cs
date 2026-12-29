using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Lumen.Diagnostics;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Api;

/// <summary>
/// Playback problems: any signed-in device reports its own, and admins read them on the settings page's Playback tab.
/// Who and what it was come from the server (the sign-in and the library), never from the report's own text.
/// </summary>
[ApiController]
[Route("Lumen")]
[Authorize]
public sealed class PlaybackProblemsController : ControllerBase
{
    private const int MaxBytes = 16 * 1024;
    private const int MaxFailures = 5;
    private const int MaxSteps = 24;

    /// <summary>
    /// How far a report may reach: a film's Play click can be hours before it fails, and one that recovered and fails
    /// again hours later is the same report, told from its first failure.
    /// </summary>
    private static readonly TimeSpan Longest = TimeSpan.FromDays(1);

    /// <summary>With no steps to go by, the server's events are listed from this long before the failure.</summary>
    private static readonly TimeSpan ServerEventsBefore = TimeSpan.FromMinutes(1);

    private readonly PlaybackProblemStore _store;
    private readonly PlaybackProblemLimiter _limiter;
    private readonly PlaybackEvents _events;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly TimeProvider _time;
    private readonly ILogger<PlaybackProblemsController> _logger;

    public PlaybackProblemsController(
        PlaybackProblemStore store,
        PlaybackProblemLimiter limiter,
        PlaybackEvents events,
        IUserManager users,
        ILibraryManager library,
        TimeProvider time,
        ILogger<PlaybackProblemsController> logger)
    {
        _store = store;
        _limiter = limiter;
        _events = events;
        _users = users;
        _library = library;
        _time = time;
        _logger = logger;
    }

    /// <summary>Records a problem, or how one reported before (the same id) went on.</summary>
    [HttpPost("PlaybackProblems")]
    [RequestSizeLimit(MaxBytes)]
    public ActionResult Report([FromBody] PlaybackReportDto? report)
    {
        if (User.GetJellyfinUserId(_logger) is not { } userId || _users.GetUserById(userId) is not { } user)
        {
            return Unauthorized();
        }

        if (report?.Failures is not { Count: > 0 } reported
            || report.Id == Guid.Empty
            || report.Outcome is null
            || !PlaybackProblems.Outcomes.ContainsKey(report.Outcome)
            || reported.Any(f => f?.Kind is null || !PlaybackProblems.Kinds.ContainsKey(f.Kind)))
        {
            return BadRequest();
        }

        if (!_limiter.TryAcquire(userId, out _))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        // Only what this user may see: a report can't be used to put another title in the log.
        // None at all when playback was refused before anything had named it.
        var item = report.ItemId == Guid.Empty ? null : _library.GetItemById<BaseItem>(report.ItemId, user);

        // The device can't always tell that a start the server refused was a song's.
        if (item?.MediaType == MediaType.Audio)
        {
            return NoContent();
        }

        var at = _time.GetUtcNow() - Seconds(report.Ago, TimeSpan.Zero, Longest);
        _store.Save(new PlaybackProblem(
            report.Id,
            userId,
            user.Username,
            item?.Id ?? Guid.Empty,
            item is null ? "Unknown title" : TitleOf(item),
            PlaybackProblems.CleanDevice(report.Device) ?? "Unknown device",
            at,
            report.Outcome,
            PlaybackProblems.CleanFact(report.Now),
            reported.TakeLast(MaxFailures).Select(Clean).ToList(),
            report.Shown is null ? null : PlaybackProblems.ErrorWindows.Contains(report.Shown) ? report.Shown : PlaybackProblems.UnknownWindow,
            Timeline(report, at, userId)));
        return NoContent();
    }

    [HttpGet("Admin/PlaybackProblems")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<IReadOnlyList<PlaybackProblem>> GetAll()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(_store.GetAll());
    }

    [HttpDelete("Admin/PlaybackProblems")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult Clear() => _store.Clear() ? NoContent() : StatusCode(StatusCodes.Status500InternalServerError);

    private static TimeSpan Seconds(double? value, TimeSpan from, TimeSpan to) =>
        TimeSpan.FromSeconds(Math.Clamp(value is { } seconds && double.IsFinite(seconds) ? seconds : 0, from.TotalSeconds, to.TotalSeconds));

    private static PlaybackFailure Clean(PlaybackFailure failure) => failure with
    {
        Code = PlaybackProblems.CleanCode(failure.Code),
        Position = Math.Clamp(failure.Position, 0, 7 * 24 * 60 * 60),
        Count = Math.Clamp(failure.Count, 1, 9999),
        Method = failure.Method is "DirectPlay" or "DirectStream" or "Transcode" ? failure.Method : null,
        Container = PlaybackProblems.CleanFact(failure.Container),
        Video = PlaybackProblems.CleanFact(failure.Video),
        Audio = PlaybackProblems.CleanFact(failure.Audio),
        Subtitles = PlaybackProblems.CleanFact(failure.Subtitles),
        Sent = PlaybackProblems.CleanFact(failure.Sent),
        Decoder = PlaybackProblems.CleanDecoder(failure.Decoder),
        Session = PlaybackProblems.ShortSession(failure.Session),
    };

    private static string TitleOf(BaseItem item) => item switch
    {
        Episode { ParentIndexNumber: { } season, IndexNumber: { } number } episode => $"{episode.SeriesName} S{season:00}E{number:00}",
        Episode episode => $"{episode.SeriesName}: {episode.Name}",
        { ProductionYear: { } year } => $"{item.Name} ({year})",
        _ => item.Name ?? "Unknown title",
    };

    /// <summary>The device's steps, and what the server was told by the same device meanwhile, oldest first.</summary>
    private List<PlaybackMoment> Timeline(PlaybackReportDto report, DateTimeOffset at, Guid userId)
    {
        var steps = (report.Steps ?? [])
            .Where(s => s?.Step is not null && PlaybackProblems.Steps.ContainsKey(s.Step))
            .TakeLast(MaxSteps)
            .Select(s => new PlaybackMoment(at + Seconds(s.At, -Longest, Longest), s.Step))
            .ToList();

        // The server hears of a start or a stop after it happened: none belongs to a step before the first one here. But the
        // first steps can be missing, as a device's first playback starts before Lumen watches it. So the title's own start
        // is listed however long ago it was, unless that playback ended: its session is what to look for in the logs.
        var from = steps.Count > 0 ? steps.Min(s => s.At) : at - ServerEventsBefore;
        var events = _events.Of(userId, User.GetJellyfinDeviceId());
        var before = events.LastOrDefault(e => e.ItemId == report.ItemId && e.At < from);
        var told = events.Where(e => e.At >= from || (e == before && e.What == PlaybackEvents.Started && e.ItemId != Guid.Empty))
            .Select(e => new PlaybackMoment(e.At, e.What, e.Session, e.Method, report.ItemId != Guid.Empty && e.ItemId != report.ItemId));
        return steps.Concat(told).OrderBy(m => m.At).ToList();
    }
}

/// <summary>
/// Body of POST /Lumen/PlaybackProblems. <c>Id</c> is the device's own, new for each playback that fails. <c>Ago</c> is how
/// many seconds ago the first failure was, by the device's clock, and each step's <c>At</c> its seconds from that failure:
/// only differences, so a device whose clock is wrong still fits the server's.
/// </summary>
public sealed record PlaybackReportDto(
    Guid Id,
    Guid ItemId,
    string? Device,
    string? Outcome,
    string? Now,
    IReadOnlyList<PlaybackFailure>? Failures,
    double? Ago = null,
    string? Shown = null,
    IReadOnlyList<PlaybackStep>? Steps = null);

/// <summary>A step on the device (<see cref="PlaybackProblems.Steps"/>), in seconds from the first failure.</summary>
public sealed record PlaybackStep(string Step, double At);
