using System.Net.Http.Headers;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.Lumen.Assets;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Diagnostics;
using Jellyfin.Plugin.Lumen.Health;
using Jellyfin.Plugin.Lumen.Health.Checks;
using Jellyfin.Plugin.Lumen.Home;
using Jellyfin.Plugin.Lumen.Home.Providers;
using Jellyfin.Plugin.Lumen.Injection;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Push;
using Jellyfin.Plugin.Lumen.Requests;
using Jellyfin.Plugin.Lumen.Storage;
using Jellyfin.Plugin.Lumen.Trakt;
using Jellyfin.Plugin.Lumen.Updates;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyfin.Plugin.Lumen;

/// <summary>Registers Lumen services with Jellyfin's web host container.</summary>
public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <summary>Sent with every Seerr, TMDB and Trakt call, so their logs show who is calling.</summary>
    internal static readonly ProductInfoHeaderValue UserAgent =
        new("Jellyfin-Plugin-Lumen", typeof(LumenPlugin).Assembly.GetName().Version?.ToString(3) ?? "0");

    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(AssetCatalog.FromEmbeddedResources(typeof(LumenPlugin).Assembly));
        serviceCollection.AddSingleton<WebStaticFiles>();
        serviceCollection.AddTransient<IStartupFilter, LumenStartupFilter>();
        serviceCollection.TryAddSingleton(TimeProvider.System);

        serviceCollection.AddSingleton<IPluginConfigPersistence, LumenPluginPersistence>();
        serviceCollection.AddSingleton<ILibraryCatalog, LibraryCatalog>();
        serviceCollection.AddSingleton<ConfigValidator>();
        serviceCollection.AddSingleton<LumenConfigReader>();
        serviceCollection.AddSingleton<ILumenConfigReader>(services => services.GetRequiredService<LumenConfigReader>());
        serviceCollection.AddSingleton<ILumenConfigStore, LumenConfigStore>();
        serviceCollection.AddTransient<TrackDefaults>();
        serviceCollection.AddTransient<IEventConsumer<UserCreatedEventArgs>, TrackDefaults>();
        serviceCollection.AddSingleton<DiagnosticsStore>();
        serviceCollection.AddSingleton<PlaybackProblemStore>();
        serviceCollection.AddSingleton<PlaybackProblemLimiter>();
        serviceCollection.AddSingleton<PlaybackEvents>();
        serviceCollection.AddTransient<IEventConsumer<PlaybackStartEventArgs>, PlaybackEventsConsumer>();
        serviceCollection.AddTransient<IEventConsumer<PlaybackStopEventArgs>, PlaybackEventsConsumer>();
        serviceCollection.AddSingleton<UpdateChecker>();
        serviceCollection.AddSingleton<IStorageScanner, StorageScanner>();
        serviceCollection.AddSingleton<StorageReportService>();

        // The optimizer. Its scheduled task isn't here: Jellyfin finds that by its interface.
        serviceCollection.AddSingleton<IOptimizeJournal, OptimizeJournal>();
        serviceCollection.AddSingleton<IOptimizeHost, JellyfinOptimizeHost>();
        serviceCollection.AddSingleton<IOptimizeTools, OptimizeTools>();
        serviceCollection.AddSingleton<OptimizeActivity>();
        serviceCollection.AddSingleton<OptimizeRunner>();
        serviceCollection.AddSingleton<OptimizeService>();
        serviceCollection.AddSingleton<OptimizeCompare>();

        serviceCollection.AddSingleton<HomeCache>();
        serviceCollection.AddSingleton<IWatchHistoryService, WatchHistoryService>();
        serviceCollection.AddSingleton<ILinkedItemsReader, LinkedItemsReader>();
        serviceCollection.AddSingleton<ITrailerLookup, TrailerLookup>();
        serviceCollection.AddSingleton<IYouTubeTrailers, YouTubeTrailers>();
        serviceCollection.AddSingleton<IImdbTrailers, ImdbTrailers>();
        serviceCollection.AddSingleton<IOnlineTrailers, OnlineTrailers>();
        serviceCollection.AddSingleton<TrailerRefreshLimiter>();
        serviceCollection.AddSingleton<IHeroService, HeroService>();
        serviceCollection.AddSingleton<IHomeDtoMapper, HomeDtoMapper>();
        serviceCollection.AddSingleton<IBadgeService, BadgeService>();
        serviceCollection.AddSingleton<IHomeService, HomeService>();

        // The Seerr client carries the admin API key in a custom header, which .NET keeps when it follows a redirect (only
        // Authorization is dropped). So it never follows one: the key only ever goes to the configured address, and
        // SeerrClient reports a redirect as an error.
        serviceCollection.AddHttpClient(SeerrClient.HttpClientName, client => client.DefaultRequestHeaders.UserAgent.Add(UserAgent))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        serviceCollection.AddHttpClient(TmdbImageCache.HttpClientName, client => client.DefaultRequestHeaders.UserAgent.Add(UserAgent));
        serviceCollection.AddSingleton<ISeerrClient, SeerrClient>();
        serviceCollection.AddSingleton<ISeerrUserMap, SeerrUserMap>();
        serviceCollection.AddSingleton<ITmdbImageCache, TmdbImageCache>();
        serviceCollection.AddSingleton<CatalogMapper>();
        serviceCollection.AddSingleton<ICatalogLogoSource, TmdbLogoSource>();
        serviceCollection.AddSingleton<ICatalogLogos, CatalogLogos>();
        serviceCollection.AddSingleton<CatalogRowAccess>();
        serviceCollection.AddSingleton<IReadyAnnouncements, ReadyAnnouncements>();
        serviceCollection.AddSingleton<IEveryonesRequests, EveryonesRequests>();
        serviceCollection.AddSingleton<IRequestProgressService, RequestProgressService>();

        // Push notifications. A push goes to the address a browser gave (checked against the known push services when
        // it's stored), and nowhere a redirect says.
        serviceCollection.AddHttpClient(WebPushClient.HttpClientName, client => client.DefaultRequestHeaders.UserAgent.Add(UserAgent))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        serviceCollection.AddSingleton<IPushSubscriptionStore, PushSubscriptionStore>();
        serviceCollection.AddSingleton<ReadyPushSignal>();
        serviceCollection.AddSingleton<IReadyPushSignal>(services => services.GetRequiredService<ReadyPushSignal>());
        serviceCollection.AddSingleton<IWebPushClient, WebPushClient>();
        serviceCollection.AddSingleton<ISignedInDevices, SignedInDevices>();
        serviceCollection.AddSingleton<IPushSender, PushSender>();
        serviceCollection.AddSingleton<PushTestLimiter>();
        serviceCollection.AddSingleton<PushSubscribeLimiter>();
        serviceCollection.AddSingleton(ReadyPushTimings.FromEnvironment());
        serviceCollection.AddHostedService<ReadyPushJob>();

        // IMDb's lookups carry nothing secret, but go only where they're sent: a redirect is reported as an error.
        serviceCollection.AddHttpClient(ImdbTrailers.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

        // Trakt's key is a custom header too, so the same rule: no redirects (TraktClient reports one as an error).
        serviceCollection.AddHttpClient(TraktClient.HttpClientName, client => client.DefaultRequestHeaders.UserAgent.Add(UserAgent))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        serviceCollection.AddSingleton<ITraktClient, TraktClient>();
        serviceCollection.AddSingleton<ITraktLists, TraktLists>();
        serviceCollection.AddSingleton<TraktCards>();
        serviceCollection.AddSingleton<ChartService>();

        // The Health tab's checks, in the order the page lists them within each group. A new check is one line here.
        serviceCollection.AddSingleton<IJellyfinFacts, JellyfinFacts>();
        serviceCollection.AddSingleton<HealthService>();
        serviceCollection.AddSingleton<IHealthCheck, LumenUpdateCheck>();
        serviceCollection.AddSingleton<IHealthCheck, CustomCssCheck>();
        serviceCollection.AddSingleton<IHealthCheck, SeerrConnectionCheck>();
        serviceCollection.AddSingleton<IHealthCheck, SeerrServicesCheck>();
        serviceCollection.AddSingleton<IHealthCheck, PushServiceCheck>();
        serviceCollection.AddSingleton<IHealthCheck, PushDevicesCheck>();
        serviceCollection.AddSingleton<IHealthCheck, PushDeliveryCheck>();
        serviceCollection.AddSingleton<IHealthCheck, SeerrWebhookCheck>();
        serviceCollection.AddSingleton<IHealthCheck, TraktKeyCheck>();
        serviceCollection.AddSingleton<IHealthCheck, TraktListsCheck>();
        serviceCollection.AddSingleton<IHealthCheck, ImdbTrailersCheck>();
        serviceCollection.AddSingleton<IHealthCheck, SegmentPluginsCheck>();
        serviceCollection.AddSingleton<IHealthCheck, SegmentLibrariesCheck>();
        serviceCollection.AddSingleton<IHealthCheck, SegmentCoverageCheck>();
        serviceCollection.AddSingleton<IHealthCheck, QuickConnectCheck>();
        serviceCollection.AddSingleton<IHealthCheck, QuickConnectAddressCheck>();

        serviceCollection.AddSingleton<IHomeSectionProvider, ContinueWatchingProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, NextUpProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, RecentlyAddedProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, BecauseYouWatchedProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, GenreProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, NewForYouProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, CuratedProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, GenresProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, CatalogTrendingProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, CatalogPopularMoviesProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, CatalogPopularShowsProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, CatalogUpcomingProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, MyRequestsProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, Top10MoviesProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, Top10ShowsProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, TraktBoxOfficeProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, TraktAnticipatedMoviesProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, TraktAnticipatedShowsProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, TraktTrendingMoviesProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, TraktTrendingShowsProvider>();
        serviceCollection.AddSingleton<IHomeSectionProvider, TraktListProvider>();
    }
}
