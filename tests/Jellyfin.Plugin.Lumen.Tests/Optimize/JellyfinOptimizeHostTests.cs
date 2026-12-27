using Jellyfin.Plugin.Lumen.Optimize;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class JellyfinOptimizeHostTests
{
    [Fact]
    public void TheFoldersOfTheChosenLibraries_AreThoseLibrariesAlone_ByTheIdJellyfinGivesThem()
    {
        var movies = Guid.NewGuid();
        var shows = Guid.NewGuid();
        var libraries = Substitute.For<ILibraryManager>();
        libraries.GetVirtualFolders().Returns(
        [
            new VirtualFolderInfo { ItemId = movies.ToString("N"), Locations = ["/media/movies", "/media/more", " "] },
            new VirtualFolderInfo { ItemId = shows.ToString("N"), Locations = ["/media/shows"] },
            new VirtualFolderInfo { ItemId = "not-an-id", Locations = ["/media/odd"] },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString("N"), Locations = null! },
        ]);
        var host = new JellyfinOptimizeHost(
            Substitute.For<IMediaEncoder>(),
            Substitute.For<IServerConfigurationManager>(),
            libraries,
            Substitute.For<ISessionManager>(),
            Substitute.For<ILibraryMonitor>());

        Assert.Equal(["/media/movies", "/media/more"], host.LibraryFolders(new HashSet<Guid> { movies }));
        Assert.Equal(["/media/shows"], host.LibraryFolders(new HashSet<Guid> { shows, Guid.NewGuid() }));
        Assert.Empty(host.LibraryFolders(new HashSet<Guid>()));
        Assert.Equal(["/media/movies", "/media/more", "/media/shows", "/media/odd"], host.LibraryFolders());
    }

    [Fact]
    public void AFilesSize_IsWhatJellyfinHasOnRecordForThatPath_AndNothingForOneItDoesNotHave()
    {
        var film = new Movie { Path = "/media/movies/Heat - 4K.mkv", Size = 1000 };
        var libraries = Substitute.For<ILibraryManager>();
        libraries.FindByPath(film.Path, false).Returns(film);
        var host = new JellyfinOptimizeHost(
            Substitute.For<IMediaEncoder>(),
            Substitute.For<IServerConfigurationManager>(),
            libraries,
            Substitute.For<ISessionManager>(),
            Substitute.For<ILibraryMonitor>());

        Assert.Equal(1000, host.SizeOf(film.Path));
        Assert.Null(host.SizeOf("/media/movies/Ronin.mkv"));
    }
}
