using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Lumen.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Lumen.Home.Providers;

/// <summary>Movies and episodes the user started but did not finish.</summary>
public sealed class ContinueWatchingProvider : IHomeSectionProvider
{
    public const string DefaultTitle = "Continue Watching";

    private readonly ILibraryManager _libraryManager;

    public ContinueWatchingProvider(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    public string Type => SectionTypes.ContinueWatching;

    public string DisplayName => DefaultTitle;

    public string Description => "Movies and episodes the viewer started but didn't finish, most recent first. When enabled, Next Up follows in this row.";

    public IReadOnlyList<SectionParameter> Parameters => [];

    public IReadOnlyList<string> Validate(SectionDefinition definition) => [];

    public Task<IReadOnlyList<HomeRow>> GetRowsAsync(HomeContext context, SectionDefinition definition, CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery(context.User)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],

            // Movies and episodes are always Video, so this changes no result. It lets the server's resumable
            // filter skip non-video rows early: ~16x faster per jellyfin#18369, and jellyfin-web sends it too.
            MediaTypes = [MediaType.Video],
            IsResumable = true,
            Recursive = true,
            IsVirtualItem = false,
            CollapseBoxSetItems = false,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = context.ItemLimit,
            DtoOptions = QueryOptions.Full(),
        });

        return Task.FromResult(HomeRow.Single(definition, DisplayName, items));
    }
}
