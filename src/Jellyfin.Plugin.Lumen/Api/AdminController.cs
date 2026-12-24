using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Diagnostics;
using Jellyfin.Plugin.Lumen.Home;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Requests;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Lumen.Api;

/// <summary>Admin-only endpoints used by the Lumen dashboard page.</summary>
[ApiController]
[Route("Lumen/Admin")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AdminController : ControllerBase
{
    /// <summary>How many Seerr user lookups the users list runs at once.</summary>
    public const int MaxConcurrentUserLookups = 4;

    private readonly ILumenConfigStore _store;
    private readonly IEnumerable<IHomeSectionProvider> _providers;
    private readonly DiagnosticsStore _diagnostics;
    private readonly ISeerrClient _seerr;
    private readonly IUserManager _users;
    private readonly IServerApplicationHost _host;

    public AdminController(
        ILumenConfigStore store,
        IEnumerable<IHomeSectionProvider> providers,
        DiagnosticsStore diagnostics,
        ISeerrClient seerr,
        IUserManager users,
        IServerApplicationHost host)
    {
        _store = store;
        _providers = providers;
        _diagnostics = diagnostics;
        _seerr = seerr;
        _users = users;
        _host = host;
    }

    /// <summary>The configuration, minus the Seerr API key (the page only learns whether one is set).</summary>
    [HttpGet("Config")]
    public ActionResult<PluginConfiguration> GetConfig()
    {
        var config = _store.Current.WithoutSecrets();

        // As the optimizer reads them, whatever way a configuration written by hand put them: the page shows a library
        // on by these, so it's never told of one the optimizer doesn't work in, nor left without one it does.
        config.OptimizeLibraries = OptimizeSettings.StoredLibraries(config.OptimizeLibraries);
        return config;
    }

    /// <summary>
    /// Saves the admin page's settings. 409 when they were made from settings that have changed since the page loaded
    /// them (nothing is saved); 400 when they're invalid, or don't say which settings they were made from: the page
    /// of a Lumen from before that was asked shows a 400's reason, and takes a 409 for a server fault.
    /// </summary>
    [HttpPost("Config")]
    public IActionResult SaveConfig([FromBody] PluginConfiguration config)
    {
        var unstated = config.SettingsRevision == 0;
        var result = _store.Save(config, ifCurrent: true);
        return result.Success
            ? NoContent()
            : result.Stale && !unstated
                ? Conflict(new ValidationErrorsDto(result.Errors))
                : BadRequest(new ValidationErrorsDto(result.Errors));
    }

    [HttpPost("Config/Reset")]
    public IActionResult Reset()
    {
        _store.ResetToDefaults();
        return NoContent();
    }

    [HttpGet("SectionTypes")]
    public ActionResult<IReadOnlyList<SectionTypeDto>> GetSectionTypes() =>
        Ok(_providers.Select(SectionTypeDto.From).OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase).ToList());

    /// <summary>Checks a Seerr address and key (the stored key when none is given) without saving them.</summary>
    [HttpPost("Seerr/Test")]
    public async Task<ActionResult<SeerrTestResultDto>> TestSeerr([FromBody] SeerrTestRequestDto body, CancellationToken cancellationToken)
    {
        if (!ConfigValidator.IsHttpUrl(body.Url))
        {
            return new SeerrTestResultDto(false, null, "Enter Seerr's address, like http://seerr:5055.");
        }

        // The stored key is only reused for the stored address: testing a new (maybe mistyped) address must never send
        // the saved key to it.
        var reuse = string.IsNullOrEmpty(body.ApiKey) && ConfigValidator.SameSeerr(body.Url, _store.Current.SeerrUrl);
        var key = reuse ? _store.Current.SeerrApiKey : body.ApiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            return new SeerrTestResultDto(
                false,
                null,
                string.IsNullOrEmpty(_store.Current.SeerrApiKey) ? "Enter Seerr's API key." : "Enter the API key for this new address.");
        }

        var endpoint = new SeerrEndpoint(new Uri(body.Url!.TrimEnd('/') + "/"), key);
        var result = await SeerrConnectionTest.RunAsync(_seerr, endpoint, cancellationToken).ConfigureAwait(false);
        return result.Ok
            ? new SeerrTestResultDto(true, result.Version, null, result.Server?.Name, result.Server?.Is(_host.SystemId))
            : new SeerrTestResultDto(false, null, result.Error);
    }

    /// <summary>
    /// Which Jellyfin server Seerr is linked to, and the users here with no Seerr account (they see no catalog).
    /// Empty when requests are off. The lookups run a few at a time and bypass the circuit breaker, so a slow Seerr
    /// neither makes this take minutes nor pauses request features for everyone.
    /// </summary>
    [HttpGet("Seerr/Users")]
    public async Task<ActionResult<SeerrUsersDto>> GetSeerrUsers(CancellationToken cancellationToken)
    {
        if (SeerrEndpoint.From(_store.Current) is not { } endpoint)
        {
            return new SeerrUsersDto(null, null, []);
        }

        var users = _users.GetUsers().ToList();
        var mapped = new bool[users.Count];
        var server = SeerrConnectionTest.TryGetJellyfinServerAsync(_seerr, endpoint, cancellationToken);
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, users.Count),
                new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentUserLookups, CancellationToken = cancellationToken },
                async (i, ct) => mapped[i] = await _seerr.GetUserByJellyfinIdForAdminAsync(endpoint, users[i].Id, ct).ConfigureAwait(false) is not null)
                .ConfigureAwait(false);
        }
        catch (SeerrException e)
        {
            await server.ConfigureAwait(false);
            return StatusCode(StatusCodes.Status502BadGateway, new ValidationErrorsDto([e.Message]));
        }

        var unmapped = users.Where((_, i) => !mapped[i]).Select(u => new UnmappedUserDto(u.Id, u.Username)).ToList();
        var linked = await server.ConfigureAwait(false);
        return new SeerrUsersDto(linked?.Name, linked?.Is(_host.SystemId), unmapped);
    }

    [HttpGet("Diagnostics")]
    public ActionResult<IReadOnlyList<DiagnosticEntry>> GetDiagnostics() => Ok(_diagnostics.GetAll());
}
