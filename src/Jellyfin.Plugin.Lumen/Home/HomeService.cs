using System.Collections.Concurrent;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Home.Providers;
using Jellyfin.Plugin.Lumen.Requests;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Home;

/// <summary>Builds the home response for a user.</summary>
public interface IHomeService
{
    Task<HomeResponseDto> GetHomeAsync(User user, CancellationToken cancellationToken);
}

/// <summary>Selects hero items.</summary>
public interface IHeroService
{
    Task<IReadOnlyList<HeroItem>> GetHeroAsync(HomeContext context, PluginConfiguration config, CancellationToken cancellationToken);
}

/// <summary>
/// A hero slide: the item and its local trailer, if any; without one, its trailer online, if "Use online trailers" is on
/// and one is known (<see cref="IOnlineTrailers"/>): an MP4 on IMDb's CDN (and its 1080p one, when IMDb has that besides),
/// else a YouTube video id.
/// </summary>
public sealed record HeroItem(BaseItem Item, Guid? TrailerItemId, string? TrailerYouTubeId = null, string? TrailerImdbUrl = null, string? TrailerImdbUrlHd = null);

/// <summary>
/// Runs the enabled section providers in parallel, each with its own timeout and exception boundary, and assembles the
/// response in configured order, then adds card badges (also guarded; a failure leaves them empty). Results are cached
/// per user in <see cref="HomeCache"/>, and requests for a user's home that arrive while it is being built share that build.
/// <para>
/// Providers make synchronous library queries that can't be interrupted, so a provider that times out is cancelled (it
/// checks its token between queries) but may run on for a while. At most <see cref="MaxConcurrentWork"/> pieces of
/// provider work run at once across all users, abandoned ones included, so a slow database can't pile up work on the
/// thread pool: new work waits for a slot, inside its own timeout.
/// </para>
/// </summary>
public sealed class HomeService : IHomeService
{
    public static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The rows whose catalog titles show as landscape cards, and so get title logos over their art: Seerr's catalog rows
    /// and My Requests. (Top 10's and Trakt's are posters, which carry their titles.)
    /// </summary>
    public static readonly IReadOnlySet<string> LogoRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SectionTypes.CatalogTrending,
        SectionTypes.CatalogPopularMovies,
        SectionTypes.CatalogPopularShows,
        SectionTypes.CatalogUpcoming,
        SectionTypes.MyRequests,
    };

    /// <summary>Enough for a few home loads at once (a load runs one piece per section, plus hero and badges).</summary>
    public static readonly int MaxConcurrentWork = Math.Max(32, Environment.ProcessorCount * 4);

    private readonly Dictionary<string, IHomeSectionProvider> _providers;
    private readonly ILumenConfigReader _config;
    private readonly IHeroService _hero;
    private readonly IWatchHistoryService _history;
    private readonly IHomeDtoMapper _mapper;
    private readonly IBadgeService _badges;
    private readonly HomeCache _cache;
    private readonly ICatalogLogos _logos;
    private readonly TimeProvider _time;
    private readonly ILogger<HomeService> _logger;
    private readonly ConcurrentDictionary<(Guid UserId, int ConfigVersion, HomeCache.CacheStamp Stamp), Lazy<Task<HomeResponseDto>>> _building = new();

    public HomeService(
        IEnumerable<IHomeSectionProvider> providers,
        ILumenConfigReader config,
        IHeroService hero,
        IWatchHistoryService history,
        IHomeDtoMapper mapper,
        IBadgeService badges,
        HomeCache cache,
        ICatalogLogos logos,
        TimeProvider time,
        ILogger<HomeService> logger)
    {
        _providers = providers.ToDictionary(p => p.Type, StringComparer.OrdinalIgnoreCase);
        _config = config;
        _hero = hero;
        _history = history;
        _mapper = mapper;
        _badges = badges;
        _cache = cache;
        _logos = logos;
        _time = time;
        _logger = logger;
    }

    /// <summary>Per-provider timeout; overridable so tests need not race a fake clock against the thread pool.</summary>
    internal TimeSpan Timeout { get; init; } = ProviderTimeout;

    /// <summary>Gets the gate on concurrently running provider work (see the class remarks); replaceable for tests.</summary>
    internal SemaphoreSlim WorkSlots { get; init; } = new(MaxConcurrentWork);

    public async Task<HomeResponseDto> GetHomeAsync(User user, CancellationToken cancellationToken)
    {
        var config = _config.Current;
        if (_cache.TryGet(user.Id, config.ConfigVersion, out var cached))
        {
            return cached;
        }

        // One build per user at a time: a second request (another tab, a reload) waits for the first one's result. Only
        // a build that started after the user's last change (watched, played) or library change is joined: the stamp is
        // part of the key. The build runs on its own, bounded by the provider timeouts, so a caller that gives up doesn't
        // fail the others.
        var build = _building.GetOrAdd(
            (user.Id, config.ConfigVersion, _cache.Stamp(user.Id)),
            key => new Lazy<Task<HomeResponseDto>>(() => BuildAndCacheAsync(user, config, key)));
        return await build.Value.WaitAsync(cancellationToken);
    }

    private async Task<HomeResponseDto> BuildAndCacheAsync(User user, PluginConfiguration config, (Guid UserId, int ConfigVersion, HomeCache.CacheStamp Stamp) key)
    {
        try
        {
            var build = new BuildState();
            var response = await BuildAsync(user, config, build, CancellationToken.None);
            _cache.Set(user.Id, config.ConfigVersion, key.Stamp, response, build.Degraded);
            return response;
        }
        finally
        {
            // The key holds this build until now, so this removes this build and never a later one.
            _building.TryRemove(key, out _);
        }
    }

    private async Task<HomeResponseDto> BuildAsync(User user, PluginConfiguration config, BuildState build, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var context = new HomeContext(user, now, () => _history.GetAsync(user, now, cancellationToken));

        var heroTask = RunGuardedAsync("hero", ct => _hero.GetHeroAsync(context, config, ct), (IReadOnlyList<HeroItem>)[], Timeout, build, cancellationToken);
        var enabled = config.Sections.Where(s => s.Enabled).ToList();
        var sectionTasks = enabled.Select(s => RunSectionAsync(context, s, build, cancellationToken)).ToList();

        var sections = await Task.WhenAll(sectionTasks);
        var hero = await heroTask;

        // Keep both providers independently configurable and fault-isolated. Even when nothing is paused,
        // the next episodes belong at Continue Watching's position, with its title and stable row id.
        var resume = enabled.FindIndex(s => string.Equals(s.Type, SectionTypes.ContinueWatching, StringComparison.OrdinalIgnoreCase));
        var next = enabled.FindIndex(s => string.Equals(s.Type, SectionTypes.NextUp, StringComparison.OrdinalIgnoreCase));
        if (resume >= 0 && next >= 0)
        {
            var items = sections[resume].Concat(sections[next])
                .SelectMany(row => row.Items)
                .DistinctBy(item => item is Episode episode && episode.SeriesId != Guid.Empty ? episode.SeriesId : item.Id)
                .ToList();
            sections[resume] = HomeRow.Single(enabled[resume], ContinueWatchingProvider.DefaultTitle, items);
            sections[next] = [];
        }

        var rows = sections.SelectMany(r => r).Where(r => r.HasContent).ToList();

        // The landscape catalog rows' logos, all at once. Those still being looked up are left out (the cards show their
        // titles as text) and carry on in the background: a home built after they're back has them.
        var logos = await RunGuardedAsync(
            "logos",
            ct => _logos.GetAsync(rows.Where(r => LogoRows.Contains(r.Type)).SelectMany(r => r.Entries ?? []).Select(e => e.Catalog).OfType<CatalogItemDto>(), ct),
            new CatalogLogoResult(new Dictionary<string, string>(), false),
            Timeout,
            build,
            cancellationToken);
        var rowDtos = rows
            .Select(r => new HomeRowDto(r.Id, _providers.GetValueOrDefault(r.Type)?.Type ?? r.Type, r.Title, MapRow(r, user)) { Entries = MapEntries(r, user, LogoRows.Contains(r.Type) ? logos.Logos : null), Source = r.Source })
            .ToList();
        var heroDtos = hero.Select(h => new HeroItemDto(_mapper.MapHero(h.Item, user), h.TrailerItemId, h.TrailerYouTubeId, h.TrailerImdbUrl, h.TrailerImdbUrlHd)).ToList();

        // Genre tiles are not titles, so they never get a badge.
        var badged = hero.Select(h => h.Item)
            .Concat(rows.Where(r => r.Type != SectionTypes.Genres).SelectMany(r => r.Items))
            .Concat(rows.SelectMany(r => r.Entries ?? []).Select(e => e.Item).OfType<BaseItem>())
            .ToList();
        var badges = await RunGuardedAsync(
            "badges",
            _ => Task.FromResult(_badges.GetBadges(context, badged)),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(),
            Timeout,
            build,
            cancellationToken);

        return new HomeResponseDto(config.ConfigVersion, heroDtos, rowDtos, badges);
    }

    private IReadOnlyList<BaseItemDto> MapRow(HomeRow row, User user)
    {
        var cards = _mapper.MapCards(row.Items, user);
        if (row.BackdropSources is { Count: > 0 } sources)
        {
            _mapper.ApplyBackdropSources(cards, sources, user);
        }

        return cards;
    }

    /// <summary>
    /// A catalog row's entries in order, their library items mapped in one batch, its catalog titles with their
    /// <paramref name="logos"/>; null for other rows.
    /// </summary>
    private List<HomeRowEntryDto>? MapEntries(HomeRow row, User user, IReadOnlyDictionary<string, string>? logos)
    {
        if (row.Entries is null)
        {
            return null;
        }

        var items = row.Entries.Select(e => e.Item).OfType<BaseItem>().ToList();
        IReadOnlyList<BaseItemDto> mapped = items.Count == 0 ? [] : _mapper.MapCards(items, user);
        using var cards = mapped.GetEnumerator();
        var entries = new List<HomeRowEntryDto>(row.Entries.Count);
        foreach (var entry in row.Entries)
        {
            if (entry.Item is not null)
            {
                if (cards.MoveNext())
                {
                    entries.Add(new HomeRowEntryDto(cards.Current, null));
                }
            }
            else if (entry.Catalog is not null)
            {
                var logo = logos?.GetValueOrDefault(entry.Catalog.Key);
                entries.Add(new HomeRowEntryDto(null, logo is null ? entry.Catalog : entry.Catalog with { Logo = logo }));
            }
        }

        return entries;
    }

    private Task<IReadOnlyList<HomeRow>> RunSectionAsync(HomeContext context, SectionDefinition section, BuildState build, CancellationToken cancellationToken)
    {
        if (!_providers.TryGetValue(section.Type, out var provider))
        {
            _logger.LogWarning("Lumen skipped section {SectionId}: unknown type {Type}", section.Id, section.Type);
            return Task.FromResult<IReadOnlyList<HomeRow>>([]);
        }

        var errors = provider.Validate(section);
        if (errors.Count > 0)
        {
            _logger.LogWarning("Lumen skipped section {SectionId} ({Type}): {Errors}", section.Id, section.Type, string.Join("; ", errors));
            return Task.FromResult<IReadOnlyList<HomeRow>>([]);
        }

        return RunGuardedAsync($"section {section.Id} ({section.Type})", ct => provider.GetRowsAsync(context, section, ct), (IReadOnlyList<HomeRow>)[], provider.Timeout ?? Timeout, build, cancellationToken);
    }

    private async Task<T> RunGuardedAsync<T>(string label, Func<CancellationToken, Task<T>> work, T fallback, TimeSpan timeout, BuildState build, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // Task.Run: providers make synchronous library calls; this lets them run in parallel and be abandoned on timeout.
            // The slot is held until the work really ends, even after the timeout gives up on it.
            return await Task.Run(
                async () =>
                {
                    await WorkSlots.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        return await work(linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        WorkSlots.Release();
                    }
                },
                linked.Token).WaitAsync(timeout, _time, cancellationToken);
        }
        catch (TimeoutException)
        {
            build.MarkDegraded();
            await linked.CancelAsync();
            _logger.LogWarning("Lumen {Label} timed out after {Timeout}", label, timeout);
            return fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            build.MarkDegraded();
            _logger.LogWarning(ex, "Lumen {Label} failed", label);
            return fallback;
        }
    }

    /// <summary>Tracks whether any part of one build hit its failure or timeout fallback.</summary>
    private sealed class BuildState
    {
        private int _degraded;

        public bool Degraded => Volatile.Read(ref _degraded) != 0;

        public void MarkDegraded() => Volatile.Write(ref _degraded, 1);
    }
}
