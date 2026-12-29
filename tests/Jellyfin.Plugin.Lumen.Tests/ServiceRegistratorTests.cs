using Jellyfin.Plugin.Lumen.Assets;
using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Home;
using Jellyfin.Plugin.Lumen.Injection;
using Jellyfin.Plugin.Lumen.Requests;
using Jellyfin.Plugin.Lumen.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests;

public class ServiceRegistratorTests
{
    [Fact]
    public async Task RegistersACompleteValidGraph()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ILibraryManager>());
        services.AddSingleton(Substitute.For<IUserDataManager>());
        services.AddSingleton(Substitute.For<IUserManager>());
        services.AddSingleton(Substitute.For<ITVSeriesManager>());
        services.AddSingleton(Substitute.For<ISimilarItemsManager>());
        services.AddSingleton(Substitute.For<IDtoService>());
        services.AddSingleton(Substitute.For<IHttpClientFactory>());
        services.AddSingleton(Substitute.For<IApplicationPaths>());
        services.AddSingleton(Substitute.For<MediaBrowser.Common.Updates.IInstallationManager>());
        services.AddSingleton(Substitute.For<MediaBrowser.Controller.Devices.IDeviceManager>());
        services.AddSingleton(Substitute.For<MediaBrowser.Controller.Configuration.IServerConfigurationManager>());
        services.AddSingleton(Substitute.For<MediaBrowser.Common.Plugins.IPluginManager>());
        services.AddSingleton(Substitute.For<MediaBrowser.Controller.Providers.IProviderManager>());
        services.AddSingleton(Substitute.For<IServerApplicationHost>());
        services.AddSingleton(Substitute.For<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>());
        services.AddSingleton(Substitute.For<MediaBrowser.Controller.Session.ISessionManager>());
        services.AddSingleton(Substitute.For<ILibraryMonitor>());
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        new ServiceRegistrator().RegisterServices(services, Substitute.For<IServerApplicationHost>());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.NotNull(provider.GetRequiredService<IHomeService>());
        Assert.NotNull(provider.GetRequiredService<ILumenConfigStore>());
        Assert.Same(provider.GetRequiredService<LumenConfigReader>(), provider.GetRequiredService<ILumenConfigReader>());
        Assert.NotNull(provider.GetRequiredService<AssetCatalog>());
        Assert.NotNull(provider.GetRequiredService<ISeerrUserMap>());
        Assert.NotNull(provider.GetRequiredService<ITmdbImageCache>());
        Assert.NotNull(provider.GetRequiredService<CatalogMapper>());
        Assert.NotNull(provider.GetRequiredService<Jellyfin.Plugin.Lumen.Trakt.ITraktLists>());
        Assert.NotNull(provider.GetRequiredService<ChartService>());
        Assert.NotNull(provider.GetRequiredService<WebStaticFiles>());
        Assert.NotNull(provider.GetRequiredService<StorageReportService>());
        Assert.NotNull(provider.GetRequiredService<Jellyfin.Plugin.Lumen.Diagnostics.PlaybackProblemLimiter>());
        Assert.IsType<Jellyfin.Plugin.Lumen.Diagnostics.PlaybackEventsConsumer>(provider.GetRequiredService<MediaBrowser.Controller.Events.IEventConsumer<PlaybackStartEventArgs>>());
        Assert.IsType<Jellyfin.Plugin.Lumen.Diagnostics.PlaybackEventsConsumer>(provider.GetRequiredService<MediaBrowser.Controller.Events.IEventConsumer<PlaybackStopEventArgs>>());
        Assert.NotNull(provider.GetRequiredService<Jellyfin.Plugin.Lumen.Optimize.OptimizeService>());
        Assert.Contains(provider.GetServices<IStartupFilter>(), f => f is LumenStartupFilter);

        // Push notifications: the job Jellyfin's host starts, and the request list's way to wake it (the same object).
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is Jellyfin.Plugin.Lumen.Push.ReadyPushJob);
        Assert.Same(provider.GetRequiredService<ReadyPushSignal>(), provider.GetRequiredService<IReadyPushSignal>());
        Assert.NotNull(provider.GetRequiredService<Jellyfin.Plugin.Lumen.Push.IPushSender>());

        Assert.NotNull(provider.GetRequiredService<Jellyfin.Plugin.Lumen.Health.HealthService>());
        Assert.Equal(
            [
                "server.update", "server.customCss", "requests.seerr", "requests.services",
                "notifications.service", "notifications.devices", "notifications.lastSend", "notifications.webhook", "trakt.key", "trakt.lists", "trailers.imdb",
                "skipIntro.plugins", "skipIntro.libraries", "skipIntro.coverage", "quickConnect.enabled", "quickConnect.address",
            ],
            provider.GetServices<Jellyfin.Plugin.Lumen.Health.IHealthCheck>().Select(c => c.Id));
        Assert.Equal(
            [
                SectionTypes.BecauseYouWatched, SectionTypes.CatalogPopularMovies, SectionTypes.CatalogPopularShows, SectionTypes.CatalogTrending,
                SectionTypes.CatalogUpcoming, SectionTypes.ContinueWatching, SectionTypes.Curated, SectionTypes.Genre, SectionTypes.Genres,
                SectionTypes.MyRequests, SectionTypes.NewForYou, SectionTypes.NextUp, SectionTypes.RecentlyAdded, SectionTypes.Top10Movies,
                SectionTypes.Top10Shows, SectionTypes.TraktAnticipatedMovies, SectionTypes.TraktAnticipatedShows, SectionTypes.TraktBoxOffice,
                SectionTypes.TraktList, SectionTypes.TraktTrendingMovies, SectionTypes.TraktTrendingShows,
            ],
            provider.GetServices<IHomeSectionProvider>().Select(p => p.Type).Order(StringComparer.Ordinal));

        // Building Jellyfin's pipeline starts compressing the client files in the background.
        var catalog = provider.GetRequiredService<AssetCatalog>();
        Assert.Null(catalog.Precompression);
        var filter = Assert.Single(provider.GetServices<IStartupFilter>().OfType<LumenStartupFilter>());
        filter.Configure(_ => { })(new ApplicationBuilder(provider));
        await catalog.Precompression!;
        Assert.True(catalog.TryGet("lumen.css", out var css));
        Assert.True(css.IsPrecompressed);

        // The admin page shows each section's one-sentence description.
        Assert.All(provider.GetServices<IHomeSectionProvider>(), p => Assert.EndsWith(".", p.Description, StringComparison.Ordinal));
    }
}
