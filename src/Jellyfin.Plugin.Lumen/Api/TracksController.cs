using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Lumen.Configuration;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Lumen.Api;

/// <summary>Personal playback defaults and an explicit, admin-only bulk action.</summary>
[ApiController]
[Route("Lumen/Tracks")]
[Authorize]
public sealed class TracksController(
    IUserManager users,
    ILocalizationManager languages,
    ILumenConfigReader config,
    TrackDefaults tracks) : ControllerBase
{
    [HttpGet]
    public ActionResult<TrackChoices> Get()
    {
        if (User.GetJellyfinUserId() is not { } id || users.GetUserById(id) is not { } user)
        {
            return Unauthorized();
        }

        return TrackDefaults.Read(users.GetUserDto(user).Configuration!);
    }

    [HttpPost]
    public async Task<IActionResult> Save([FromBody] TrackChoices choices)
    {
        if (User.GetJellyfinUserId() is not { } id || users.GetUserById(id) is not { } user)
        {
            return Unauthorized();
        }

        if (!user.EnableUserPreferenceAccess && !user.HasPermission(PermissionKind.IsAdministrator))
        {
            return Forbid();
        }

        if (!TrackDefaults.Valid(choices, languages))
        {
            return BadRequest();
        }

        await tracks.ApplyAsync(user, choices).ConfigureAwait(false);
        return NoContent();
    }

    [HttpPost("Apply")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<ApplyTracksResult>> Apply([FromQuery] int version, CancellationToken cancellationToken)
    {
        var settings = config.Current;
        if (version != settings.ConfigVersion || !settings.Enabled || !settings.SeedTrackDefaults)
        {
            return Conflict();
        }

        var choices = TrackDefaults.Template(settings);
        if (!TrackDefaults.Valid(choices, languages))
        {
            return BadRequest();
        }

        var updated = 0;
        foreach (var id in users.GetUsers().Select(u => u.Id).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (users.GetUserById(id) is { } user)
            {
                await tracks.ApplyAsync(user, choices).ConfigureAwait(false);
                updated++;
            }
        }

        return new ApplyTracksResult(updated);
    }
}

public sealed record ApplyTracksResult(int Updated);
