package io.turnal.lumen.tv

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class TitleInfoTest {
    private val library = Library(emptyList(), emptyList(), previewDelay = 4, onlinePreviews = true)

    @Test fun episodeKeepsItsPlaybackTargetAndUsesSeriesCastAndTrailer() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "device")
            server.enqueue(MockResponse().setBody("""
                {"Id":"ep","Type":"Episode","Name":"Pilot","SeriesId":"show","Overview":"Plot",
                 "UserData":{"PlaybackPositionTicks":900000000},
                 "People":[{"Name":"Sky","Type":"GuestStar"},{"Name":"Pat","Type":"Director"}]}
            """))
            server.enqueue(MockResponse().setBody("""
                {"Id":"show","Type":"Series","Name":"Show","LocalTrailerCount":1,"Genres":["Drama"],
                 "People":[{"Name":"Sky","Type":"Actor"},{"Name":"Chris","Type":"Actor",
                   "Id":"p","Role":"Ben","PrimaryImageTag":"tag"}]}
            """))
            server.enqueue(MockResponse().setBody("""[{"Id":"local"}]"""))
            runBlocking {
                val info = client.info(Title("Pilot", "Episode", "ep"))
                assertEquals("ep", info.title.id)
                assertEquals(90000L, info.title.positionMs)
                assertEquals("Plot", info.title.overview)
                assertEquals("Pat", info.director)
                assertEquals(listOf("Drama"), info.genres)
                assertEquals(listOf(Person("Sky",""), Person("Chris","Ben","Items/p/Images/Primary","p")), info.cast)
                assertEquals(Trailer(localId = "local"), client.preview(info, library))
            }
            assertEquals("/media/Items/ep", server.takeRequest().path)
            assertEquals("/media/Items/show", server.takeRequest().path)
            assertEquals("/media/Items/show/LocalTrailers", server.takeRequest().path)
        }
    }

    @Test fun detailPreviewDoesNotDependOnTheHeroHavingATrailer() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "device")
            server.enqueue(MockResponse().setBody("""{"Hero":[{"Item":{"Id":"a","Name":"A","Type":"Movie"}}]}"""))
            server.enqueue(MockResponse().setBody("""{"TrailerPreview":true,"YouTubeTrailers":true}"""))
            val url = "https://imdb-video.media-imdb.com/movie.mp4"
            server.enqueue(MockResponse().setBody("""{"ImdbUrlHd":"$url"}"""))
            runBlocking {
                val home = client.home()
                val info = TitleInfo(Title("Movie", "Movie", "film"))
                assertNull(client.preview(info, home.copy(previewDelay = null)))
                assertNull(client.preview(info, home.copy(onlinePreviews = false)))
                assertEquals(Trailer(remote = url), client.preview(info, home))
            }
            assertEquals(3, server.requestCount)
            server.takeRequest()
            server.takeRequest()
            assertEquals("/media/Lumen/Items/film/Trailer", server.takeRequest().path)
        }
    }

    @Test fun catalogIncludesCastAndPlayableRecommendations() {
        val movie = JSONObject("""
            {"Title":"Film","MediaType":"movie","TmdbId":5,"Runtime":117,"GenreNames":["Family"],
             "Cast":[{"Name":"Mia","Character":"Lauren","Photo":"portrait.jpg"}],
             "Recommendations":[{"Title":"Film 2","MediaType":"movie","TmdbId":9,"JellyfinItemId":"two"}]}
        """)
        val info = movie.titleInfo(movie.catalogTitle())
        assertEquals("Lumen/Requests/Title/movie/5", info.title.catalogPath)
        assertEquals("Movie   ·   1h 57m", detailMetadata(info))
        assertEquals("Lumen/Requests/Image/w185/portrait.jpg", info.cast.single().photo)
        assertTrue(info.related.single().playable)
    }

    @Test fun similarRowsSkipTheCurrentItemDuplicatesAndUnplayableTypes() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "device")
            server.enqueue(MockResponse().setBody("""
                {"Items":[{"Id":"a","Name":"A","Type":"Movie"},{"Id":"b","Name":"B","Type":"Series"},
                {"Id":"b","Name":"B","Type":"Series"},{"Id":"c","Name":"C","Type":"Folder"}]}
            """))
            assertEquals(listOf("b"), runBlocking { client.related("a").map { it.id } })
            assertEquals("/media/Items/a/Similar?limit=12&fields=Overview", server.takeRequest().path)
        }
    }

    @Test fun selectingAnotherSeasonResetsOnlyEpisodeSelection() {
        val page = DetailPage(Title("Show", "Series", "s"))
        page.selectSeason(Title("Season 1", "Season", "1"))
        page.episodes = listOf(Title("Pilot", "Episode"))
        page.positions[SectionRow.EPISODES] = 4
        page.positions[SectionRow.RELATED] = 2
        page.selectSeason(Title("Season 2", "Season", "2"))
        assertNull(page.episodes)
        assertEquals(0, page.positions[SectionRow.EPISODES])
        assertEquals(2, page.positions[SectionRow.RELATED])
    }
}
