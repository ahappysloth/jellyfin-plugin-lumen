using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Lumen.Api;

/// <summary>
/// The Optimize tab of Lumen's settings (admins only). Nothing here takes a path from the page: files are named by
/// the ids of the optimizer's own records, which hold the paths it wrote.
/// </summary>
[ApiController]
[Route("Lumen/Admin/Optimize")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class OptimizeController : ControllerBase
{
    private readonly StorageReportService _storage;
    private readonly ILumenConfigStore _config;
    private readonly OptimizeService _optimizer;
    private readonly IOptimizeJournal _journal;
    private readonly ITaskManager _tasks;
    private readonly OptimizeCompare _compare;

    public OptimizeController(StorageReportService storage, ILumenConfigStore config, OptimizeService optimizer, IOptimizeJournal journal, ITaskManager tasks, OptimizeCompare compare)
    {
        _storage = storage;
        _config = config;
        _optimizer = optimizer;
        _journal = journal;
        _tasks = tasks;
        _compare = compare;
    }

    /// <summary>
    /// What optimizing would save, from the storage scan (which starts when there is none, or it's stale). Read-only:
    /// it reads Jellyfin's database, never a media file.
    /// </summary>
    /// <param name="codec">The codec to preview (<c>hevc</c> or <c>h264</c>), so the page can show a choice before
    /// it's saved; the saved one when absent.</param>
    /// <param name="libraries">The ids of the libraries to preview, with commas between them, for the same reason;
    /// the saved ones when absent. With no id among them the preview is of every library: the page sends
    /// <c>none</c> for no library turned on, since an empty value arrives here as an absent one.</param>
    /// <param name="quality">The quality to preview (<c>standard</c>, <c>higher</c> or <c>highest</c>), likewise.</param>
    /// <param name="hdMbps">The data rate 1080p must be over to be optimized, in Mbps (0 for any), likewise.</param>
    /// <param name="uhdMbps">The same for 4K.</param>
    /// <param name="cancellationToken">Stops waiting for the scan.</param>
    [HttpGet("Preview")]
    public async Task<ActionResult<OptimizePreviewStatusDto>> Preview(
        [FromQuery] string? codec,
        [FromQuery] string? libraries,
        [FromQuery] string? quality,
        [FromQuery] int? hdMbps,
        [FromQuery] int? uhdMbps,
        CancellationToken cancellationToken)
    {
        if (codec is not null && !OptimizeSettings.IsCodec(codec))
        {
            return BadRequest(new ValidationErrorsDto(["Optimize to HEVC or H.264."]));
        }

        if (!OptimizeSettings.IsMbps(hdMbps ?? 0) || !OptimizeSettings.IsMbps(uhdMbps ?? 0))
        {
            return BadRequest(new ValidationErrorsDto([OptimizeSettings.UnknownMbps]));
        }

        if (quality is not null && !OptimizeSettings.IsQuality(quality))
        {
            return BadRequest(new ValidationErrorsDto([OptimizeSettings.UnknownQuality]));
        }

        var settings = OptimizeSettings.From(_config.Current);
        settings = settings with
        {
            Codec = codec ?? settings.Codec,
            Quality = quality ?? settings.Quality,
            HdMbps = hdMbps ?? settings.HdMbps,
            UhdMbps = uhdMbps ?? settings.UhdMbps,
        };
        var chosen = libraries is null ? settings.LibraryIds() : OptimizeSettings.IdsOf(OptimizeSettings.LibrariesOf(libraries.Split(',')));
        var (status, files) = await _storage.GetScanAsync(false, cancellationToken).ConfigureAwait(false);
        var preview = status.Report is { } report && files is not null
            ? OptimizePreview.Build(files, report.Libraries, settings.Codec, settings.Quality, report.ComputedAt, OptimizePreview.Known(_journal, settings, DateTimeOffset.UtcNow), chosen)
            : null;
        return new OptimizePreviewStatusDto(status.State, preview, status.Error);
    }

    /// <summary>What the optimizer is doing and has done.</summary>
    /// <param name="all">Whether to list every result that can still be undone, not only the latest results.</param>
    [HttpGet("Status")]
    public ActionResult<OptimizeStatusDto> Status([FromQuery] bool all = false) => _optimizer.Status(all);

    /// <summary>Starts a run now, as Jellyfin's scheduled task (unless one is running). Only once the optimizer is
    /// turned on and saved, or to put right a swap that was interrupted: a run does nothing otherwise.</summary>
    [HttpPost("Start")]
    public ActionResult<OptimizeStatusDto> Start()
    {
        if (!_config.Current.OptimizeEnabled && !_optimizer.Interrupted())
        {
            return BadRequest(new ValidationErrorsDto(["Turn the optimizer on and save, then start it."]));
        }

        _tasks.QueueIfNotRunning<OptimizeTask>();
        return _optimizer.Status();
    }

    /// <summary>Stops the run. The file being encoded is left as it was.</summary>
    [HttpPost("Stop")]
    public ActionResult<OptimizeStatusDto> Stop()
    {
        _tasks.CancelIfRunning<OptimizeTask>();
        return _optimizer.Status();
    }

    /// <summary>Puts a finished file's original back and takes the optimized file away.</summary>
    /// <param name="id">The result's id, from <see cref="Status"/>.</param>
    [HttpPost("Results/{id}/Undo")]
    public ActionResult<OptimizeStatusDto> Undo([FromRoute] string id)
    {
        var (found, problem) = _optimizer.Undo(id);
        if (!found)
        {
            return NotFound();
        }

        return problem is null ? _optimizer.Status() : Conflict(new ValidationErrorsDto([problem]));
    }

    /// <summary>Marks a file that failed, saved nothing or was undone to be tried again at the next run.</summary>
    /// <param name="id">The result's id, from <see cref="Status"/>.</param>
    [HttpPost("Results/{id}/Retry")]
    public ActionResult<OptimizeStatusDto> Retry([FromRoute] string id)
    {
        var (found, problem) = _optimizer.Retry(id);
        if (!found)
        {
            return NotFound();
        }

        return problem is null ? _optimizer.Status() : Conflict(new ValidationErrorsDto([problem]));
    }

    /// <summary>Puts a finished file's original back and starts a run that makes it again, at the quality saved now.</summary>
    /// <param name="id">The result's id, from <see cref="Status"/>.</param>
    /// <param name="cancellationToken">Stops looking whether it can be made again.</param>
    [HttpPost("Results/{id}/Redo")]
    public async Task<ActionResult<OptimizeStatusDto>> Redo([FromRoute] string id, CancellationToken cancellationToken)
    {
        var (found, problem) = await _optimizer.RedoAsync(id, cancellationToken).ConfigureAwait(false);
        if (!found)
        {
            return NotFound();
        }

        if (problem is not null)
        {
            return Conflict(new ValidationErrorsDto([problem]));
        }

        _tasks.QueueIfNotRunning<OptimizeTask>();
        return _optimizer.Status();
    }

    /// <summary>Which result a title in the library can be compared by, for its page's menu: none for most.</summary>
    /// <param name="itemId">The title's item id.</param>
    [HttpGet("Items/{itemId:guid}/Comparable")]
    public ActionResult<OptimizeComparableDto> Comparable([FromRoute] Guid itemId) => new OptimizeComparableDto(_compare.ResultOf(itemId));

    /// <summary>What there is to compare of a result: the optimized file and the original that's still kept.</summary>
    /// <param name="id">The result's id.</param>
    /// <param name="cancellationToken">Stops looking.</param>
    [HttpGet("Results/{id}/Compare")]
    public async Task<ActionResult<OptimizeCompareDto>> Compare([FromRoute] string id, CancellationToken cancellationToken)
    {
        var (found, problem, pair) = await _compare.LookAsync(id, cancellationToken).ConfigureAwait(false);
        if (!found)
        {
            return NotFound();
        }

        return pair is null ? Conflict(new ValidationErrorsDto([problem!])) : pair;
    }

    /// <summary>A short piece of both versions as one video, the original above the optimized one. While it's being made
    /// the answer is 202 with how far that has got, and the page asks again; it's sent once.</summary>
    /// <param name="id">The result's id.</param>
    /// <param name="at">Where in the film it starts, in seconds.</param>
    /// <param name="detail">For a picture wider than 1080p's: its middle at full size, not all of it made smaller.</param>
    /// <param name="cancellationToken">The page was closed, or asks for another piece.</param>
    [HttpGet("Results/{id}/Compare/Clip")]
    public async Task<IActionResult> CompareClip([FromRoute] string id, [FromQuery] int at, [FromQuery] bool detail, CancellationToken cancellationToken)
    {
        var clip = await _compare.ClipAsync(id, at, detail, cancellationToken).ConfigureAwait(false);
        if (!clip.Found)
        {
            return NotFound();
        }

        if (clip.Problem is { } problem)
        {
            return Conflict(new ValidationErrorsDto([problem]));
        }

        Response.Headers.CacheControl = "no-store";
        return clip.Clip is { } video ? File(video, "video/mp4") : Accepted(new OptimizeClipDto(clip.Percent));
    }

    /// <summary>The kept originals the next run would delete if they were kept only this many days: the page asks
    /// before it saves fewer days than the ones kept already have had. A conflict when the history can't be read.</summary>
    /// <param name="days">The days originals would be kept.</param>
    [HttpGet("Originals/Due")]
    public ActionResult<OptimizeDueDto> OriginalsDue([FromQuery] int days) =>
        _optimizer.OriginalsDue(days) is { } due ? due : Conflict(new ValidationErrorsDto(["Lumen can't read its optimizer history."]));

    /// <summary>Deletes kept originals, which is what frees the space: one result's, or all of them. An original is
    /// deleted only while its optimized file is still in place, unchanged and smaller; those whose file was since
    /// replaced are named in the answer instead, for <see cref="HoldReplaced"/>.</summary>
    /// <param name="id">One result's id; every kept original when absent.</param>
    /// <param name="set">With no id: the <see cref="OptimizeDoneDto.OriginalsSet"/> from the status the admin was shown
    /// and agreed to. Deleting can't be undone, so when the originals kept now aren't exactly those, nothing is
    /// deleted and the page asks again.</param>
    /// <param name="skipReplaced">How many of the originals of replaced files the admin was already asked about and
    /// kept: the answer names the ones after those.</param>
    [HttpPost("Originals/Delete")]
    public ActionResult<OptimizeDeletedDto> DeleteOriginals([FromQuery] string? id, [FromQuery] string? set, [FromQuery] int skipReplaced = 0)
    {
        if (id is null && string.IsNullOrEmpty(set))
        {
            return BadRequest(new ValidationErrorsDto(["Say which originals are to be deleted."]));
        }

        return _optimizer.DeleteOriginals(id, set, skipReplaced) is { } done
            ? done
            : Conflict(new ValidationErrorsDto(["The kept originals have changed since this page loaded. Check the new total and confirm again."]));
    }

    /// <summary>Holds, to be deleted a day from now, the kept originals of files that were since replaced in the
    /// library (an upgrade by Radarr or Sonarr, or an edit), which <see cref="DeleteOriginals"/> never deletes: it
    /// names them instead, and the admin agrees to those by name. Each is held only if the file the admin was shown
    /// is still the one there, and deleted after the day only if it still is; <see cref="KeepOriginals"/> takes the
    /// agreement back.</summary>
    /// <param name="agreed">The entries of <see cref="OptimizeDeletedDto.Replaced"/> the admin agreed to, as they
    /// were given.</param>
    [HttpPost("Originals/HoldReplaced")]
    public ActionResult<OptimizeDeletedDto> HoldReplaced([FromBody] IReadOnlyList<OptimizeReplacedDto>? agreed)
    {
        if (agreed is not { Count: > 0 and <= OptimizeService.ReplacedPerQuestion } || agreed.Any(a => a is null || string.IsNullOrEmpty(a.Id) || string.IsNullOrEmpty(a.Seen)))
        {
            return BadRequest(new ValidationErrorsDto(["Say which originals are to be deleted, as the page was given them."]));
        }

        return _optimizer.HoldReplaced(agreed);
    }

    /// <summary>Keeps after all every original that is held to be deleted (see <see cref="HoldReplaced"/>).</summary>
    [HttpPost("Originals/Keep")]
    public ActionResult<OptimizeStatusDto> KeepOriginals() =>
        _optimizer.KeepHeld() is { } problem ? Conflict(new ValidationErrorsDto([problem])) : _optimizer.Status();
}
