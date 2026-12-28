namespace Jellyfin.Plugin.Lumen.Api;

/// <summary>
/// A title from Seerr's catalog that the server may or may not have (requests design spec, §3). <c>Poster</c> and
/// <c>Backdrop</c> are TMDB file names (no leading slash) for <c>/Lumen/Requests/Image/{size}/{file}</c>.
/// <c>JellyfinItemId</c> ("N" format) is set only when the title is available and this user can see the item.
/// </summary>
public record CatalogItemDto(
    string Key,
    string MediaType,
    int TmdbId,
    string Title,
    int? Year,
    string? Overview,
    double? Rating,
    IReadOnlyList<string> GenreNames,
    string? Poster,
    string? Backdrop,
    string State,
    string? JellyfinItemId)
{
    /// <summary>
    /// Gets the title's logo, a TMDB file name like <see cref="Poster"/>: set only in the home screen's landscape catalog
    /// rows, over the art (<see cref="Requests.CatalogLogos"/>). Without one the card shows the title as text instead.
    /// </summary>
    public string? Logo { get; init; }
}

/// <summary>Response of GET /Lumen/Requests/Title/{mediaType}/{tmdbId}: the item plus details for the title page.</summary>
public sealed record CatalogTitleDto : CatalogItemDto
{
    public CatalogTitleDto(CatalogItemDto item)
        : base(item)
    {
    }

    /// <summary>Runtime in minutes (movies).</summary>
    public int? Runtime { get; init; }

    /// <summary>A YouTube watch URL, opened in a new tab by the client.</summary>
    public string? TrailerUrl { get; init; }

    public IReadOnlyList<CatalogCastDto> Cast { get; init; } = [];

    /// <summary>TV only (empty for movies): seasons 1+ in ascending order, each with its own state.</summary>
    public IReadOnlyList<CatalogSeasonDto> Seasons { get; init; } = [];

    public IReadOnlyList<CatalogItemDto> Recommendations { get; init; } = [];

    /// <summary>Whether to offer a Request button: the user may request this media type and something is left to request.</summary>
    public bool CanRequest { get; init; }
}

/// <summary>A cast member. <c>Photo</c> is a TMDB file name, like <see cref="CatalogItemDto.Poster"/>.</summary>
public sealed record CatalogCastDto(int TmdbId, string Name, string? Character, string? Photo);

/// <summary>A season of a catalog show.</summary>
public sealed record CatalogSeasonDto(int Number, string Name, int EpisodeCount, string State);

/// <summary>Response of GET /Lumen/Requests/Search.</summary>
public sealed record CatalogSearchDto(IReadOnlyList<CatalogItemDto> Results, int Page, int TotalPages);

/// <summary>Body of POST /Lumen/Requests. For TV, null or empty <c>Seasons</c> requests all seasons.</summary>
public sealed record CatalogRequestDto(string? MediaType, int TmdbId, IReadOnlyList<int>? Seasons);

/// <summary>Response of POST /Lumen/Requests.</summary>
public sealed record RequestResultDto(string State, bool NeedsApproval);

/// <summary>An error message to show the user.</summary>
public sealed record ErrorDto(string Error);

/// <summary>
/// One title the user has requested, with how its request is going (request progress design note, 2026-11-12).
/// <c>Status</c> is a <see cref="Requests.RequestProgressState"/>. <c>Percent</c> is null without a download to measure;
/// <c>SecondsLeft</c> is counted from when the response was made (never a time, so a TV's wrong clock doesn't matter);
/// <c>EpisodesDone</c>/<c>EpisodesTotal</c> are set for a show with more than one episode in the download queue.
/// <c>Announce</c>: it became ready since Lumen saw it in flight and the user hasn't been told yet (POST Announced).
/// <c>Reason</c>: why it's waiting or failed, to show as it is; null when the server didn't say (Seerr never does).
/// </summary>
public sealed record MyRequestDto(
    IReadOnlyList<int> RequestIds,
    CatalogItemDto Item,
    string Status,
    double? Percent,
    int? SecondsLeft,
    int? EpisodesDone,
    int? EpisodesTotal,
    DateTimeOffset? RequestedAt,
    bool Announce,
    RequesterDto? RequestedBy = null,
    string? Reason = null);

/// <summary>
/// Who filed a request, in everyone's requests (GET /Lumen/Requests/All). <c>UserId</c> ("N" format) and
/// <c>ImageTag</c> (for <c>/Users/{id}/Images/Primary</c>) are set when they're a Jellyfin user; otherwise <c>Name</c> is
/// their Seerr name, or null when Seerr didn't say.
/// </summary>
public sealed record RequesterDto(string? Name, Guid? UserId, string? ImageTag);

/// <summary>
/// Response of GET /Lumen/Requests/All: every user's most recent requested titles, newest first, one entry per title and
/// requester. <c>Partial</c>: some titles couldn't be described in time and are left out of this answer (ask again).
/// </summary>
public sealed record AllRequestsDto(IReadOnlyList<MyRequestDto> Requests, bool Partial);

/// <summary>Response of GET /Lumen/Requests/Mine: the user's requested titles, newest first.</summary>
public sealed record MyRequestsDto(IReadOnlyList<MyRequestDto> Requests);

/// <summary>Body of POST /Lumen/Requests/Announced: requests whose "ready" pop-up has been shown.</summary>
public sealed record AnnouncedDto(IReadOnlyList<int>? RequestIds);
