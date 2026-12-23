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

    private readonly PlaybackProblemStore _store;
    private readonly PlaybackProblemLimiter _limiter;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly TimeProvider _time;
    private readonly ILogger<PlaybackProblemsController> _logger;

    public PlaybackProblemsController(
        PlaybackProblemStore store,
        PlaybackProblemLimiter limiter,
        IUserManager users,
        ILibraryManager library,
        TimeProvider time,
        ILogger<PlaybackProblemsController> logger)
    {
        _store = store;
        _limiter = limiter;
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
        var item = _library.GetItemById<BaseItem>(report.ItemId, user);
        _store.Save(new PlaybackProblem(
            report.Id,
            userId,
            user.Username,
            item?.Id ?? Guid.Empty,
            item is null ? "Unknown title" : TitleOf(item),
            PlaybackProblems.CleanDevice(report.Device) ?? "Unknown device",
            _time.GetUtcNow(),
            report.Outcome,
            PlaybackProblems.CleanFact(report.Now),
            reported.TakeLast(MaxFailures).Select(Clean).ToList()));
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
    };

    private static string TitleOf(BaseItem item) => item switch
    {
        Episode { ParentIndexNumber: { } season, IndexNumber: { } number } episode => $"{episode.SeriesName} S{season:00}E{number:00}",
        Episode episode => $"{episode.SeriesName}: {episode.Name}",
        { ProductionYear: { } year } => $"{item.Name} ({year})",
        _ => item.Name ?? "Unknown title",
    };
}

/// <summary>Body of POST /Lumen/PlaybackProblems. <c>Id</c> is the device's own, new for each playback that fails.</summary>
public sealed record PlaybackReportDto(
    Guid Id,
    Guid ItemId,
    string? Device,
    string? Outcome,
    string? Now,
    IReadOnlyList<PlaybackFailure>? Failures);
