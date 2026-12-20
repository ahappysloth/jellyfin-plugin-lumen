package io.turnal.lumen.tv

import java.io.IOException
import java.time.LocalDate
import java.time.ZoneId
import java.util.Locale
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class DiscoveryTest {
    @Test fun partialShowKeepsOfferWithoutDuplicatingItsLibraryCard() {
        val show = Title("Lake", "Series", "ab-cd")
        val offer = show.copy(id = "ABCD", catalogPath = "Lumen/Requests/Title/tv/1")
        val sections = searchSections(emptyList(), listOf(show), emptyList(), emptyList(), listOf(offer))
        assertEquals(show.copy(catalogPath = offer.catalogPath), sections.single().titles.single())
        assertEquals(offer, searchSections(emptyList(), emptyList(), emptyList(), emptyList(), listOf(offer)).single().titles.single())
    }

    @Test fun genreGridUsesGenreFilterInsteadOfCollectionParent() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            server.enqueue(MockResponse().setBody("""{"Items":[]}"""))
            runBlocking { client.collectionTitles("g1", genre = true) }
            val url = server.takeRequest().requestUrl!!
            assertEquals("g1", url.queryParameter("genreIds"))
            assertNull(url.queryParameter("parentId"))
        }
    }

    @Test fun onlyMovieLibrariesOfferResumableFilter() {
        assertEquals(Filter.STARTED, Filter.UNPLAYED.nextFor(Collection("Movies", "Movie")))
        assertEquals(Filter.PLAYED, Filter.UNPLAYED.nextFor(Collection("Shows", "Series")))
        assertEquals(Filter.PLAYED, Filter.UNPLAYED.nextFor(null))
    }

    @Test fun facetsSortGenresAndGroupYearsIntoDecades() {
        val parsed = facets(JSONObject("""
            {"Genres":["drama","Action","Drama ",""],"Years":[1999,2024,2021,1995,0],"OfficialRatings":["PG-13","R","PG-13"]}
        """))
        assertEquals(listOf("Action", "drama", "Drama"), parsed.genres)
        assertEquals(listOf(2020, 1990), parsed.decades)
        assertEquals(listOf(2024, 2021, 1999, 1995), parsed.years)
        val specific = Narrow(decade = 2020).with(Tool.YEAR, "year:2021")
        assertEquals(Narrow(year = 2021), specific)
        assertEquals("2021", facetLabel(Tool.YEAR, facetValue(Tool.YEAR, specific)))
        assertEquals(Narrow(decade = 1990), specific.with(Tool.YEAR, "1990"))
        assertEquals(listOf("PG-13", "R"), parsed.ratings)
        assertEquals("2020,2021,2022,2023,2024,2025,2026,2027,2028,2029", decadeYears(2020))
    }

    @Test fun libraryToolsHideFacetsForCollectionsAndFavoritesHaveNoShowSwitch() {
        val all = Facets(listOf("Action"), listOf(2020), listOf("PG"))
        assertEquals(Tool.entries, browseTools(library = true, boxSets = false, facets = all))
        assertEquals(listOf(Tool.SORT, Tool.SHOW), browseTools(library = true, boxSets = true, facets = all))
        assertEquals(listOf(Tool.SORT, Tool.FILTER), browseTools(library = false, boxSets = false, facets = Facets()))
    }

    @Test fun facetChipsStartWithAllAndRoundTripThroughNarrow() {
        val all = Facets(listOf("Action"), listOf(2020), listOf("PG"))
        assertEquals(listOf(null, "2020"), facetOptions(Tool.YEAR, all))
        val narrow = Narrow().with(Tool.YEAR, "2020").with(Tool.GENRE, "Action").with(Tool.RATING, "PG")
        assertEquals(Narrow("Action", 2020, "PG"), narrow)
        assertEquals("2020s", facetLabel(Tool.YEAR, facetValue(Tool.YEAR, narrow)))
        assertEquals(Narrow("Action", null, "PG"), narrow.with(Tool.YEAR, null))
        assertEquals("All genres", facetLabel(Tool.GENRE, null))
    }

    @Test fun browseSendsFacetsAndListsBoxSetsOfTheLibrary() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            repeat(3) { server.enqueue(MockResponse().setBody("""{"Items":[],"TotalRecordCount":0}""")) }
            runBlocking {
                client.browse(Collection("Films", "Movie", "m"), false, "", 0, narrow = Narrow("Sci-Fi & Fantasy", 1990, "PG-13"))
                client.browse(Collection("Films", "Movie", "m"), false, "", 0, boxSets = true)
                client.facets(Collection("Films", "Movie", "m"))
            }
            val narrowed = server.takeRequest().requestUrl!!
            assertEquals("Sci-Fi & Fantasy", narrowed.queryParameter("genres"))
            assertEquals(decadeYears(1990), narrowed.queryParameter("years"))
            assertEquals("PG-13", narrowed.queryParameter("officialRatings"))
            assertEquals("Movie", narrowed.queryParameter("includeItemTypes"))
            val boxSets = server.takeRequest().requestUrl!!
            assertEquals("BoxSet", boxSets.queryParameter("includeItemTypes"))
            assertEquals("m", boxSets.queryParameter("parentId"))
            assertNull(boxSets.queryParameter("genres"))
            val filters = server.takeRequest().requestUrl!!
            assertEquals("/proxy/Items/Filters", filters.encodedPath)
            assertEquals("m", filters.queryParameter("parentId"))
        }
    }

    @Test fun demoYearFacetNarrowsTheSampleGrid() {
        val decade = sampleFacets().decades.first()
        val page = samplePage(null, false, "").narrowed(Narrow(decade = decade))
        assertTrue(page.items.isNotEmpty())
        assertTrue(page.items.all { it.year.toInt() / 10 * 10 == decade })
        assertTrue(samplePage(null, false, "").narrowed(Narrow(decade = 1900)).items.isEmpty())
    }

    private fun item(id: String, type: String, extra: String = "") = """{"Id":"$id","Name":"$id","Type":"$type"$extra}"""

    @Test fun searchListsEachKindThenPeopleThenTitlesToRequest() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse {
                    val url = request.requestUrl!!
                    val body = when (url.encodedPath) {
                        "/proxy/Items" -> {
                            assertEquals("lake", url.queryParameter("searchTerm"))
                            when (url.queryParameter("includeItemTypes")) {
                                "Movie" -> """{"Items":[${item("m1", "Movie")}]}"""
                                "Series" -> """{"Items":[]}"""
                                "Episode" -> """{"Items":[${item("e1", "Episode", ""","SeriesName":"Lake","ParentIndexNumber":1,"IndexNumber":2""")}]}"""
                                else -> return MockResponse().setResponseCode(400)
                            }
                        }
                        "/proxy/Persons" -> """{"Items":[${item("p1", "Person", ""","ImageTags":{"Primary":"t"}""")}]}"""
                        "/proxy/Lumen/Requests/Status" -> """{"Enabled":true}"""
                        "/proxy/Lumen/Requests/Search" -> """{"Results":[
                            {"Title":"Owned","MediaType":"movie","TmdbId":1,"JellyfinItemId":"m1"},
                            {"Title":"Wanted","MediaType":"tv","TmdbId":2}]}"""
                        else -> return MockResponse().setResponseCode(404)
                    }
                    return MockResponse().setBody(body)
                }
            }
            val sections = runBlocking { client.search(" lake ") }
            assertEquals(listOf("Movies", "Episodes", "People", "More to request"), sections.map { it.name })
            assertEquals(SearchStyle.LANDSCAPE, sections[1].style)
            assertEquals("Lake  ·  S1 E2", sections[1].titles.single().name)
            val person = sections[2].titles.single()
            assertEquals("Person" to "Items/p1/Images/Primary", person.kind to person.poster)
            assertEquals(listOf("Wanted"), sections[3].titles.map { it.name })
        }
    }

    @Test fun searchFailsOnlyWhenEveryLibraryKindFails() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest) = MockResponse().setResponseCode(500)
            }
            assertThrows(IOException::class.java) { runBlocking { client.search("x") } }
        }
        assertEquals(listOf("Movies", "Shows"), sampleSearch("tidal").map { it.name })
    }

    @Test fun libraryCastKeepsPersonIdsAndPersonPagesShowLifeFacts() {
        val movie = JSONObject("""{"Id":"m","Name":"M","Type":"Movie","People":[
            {"Id":"a","Name":"Ann","Role":"Lead","Type":"Actor","PrimaryImageTag":"t"},
            {"Name":"Nobody","Role":"Extra","Type":"Actor"}]}""").titleInfo(Title("M", "Movie", "m"))
        assertEquals(Title("Ann", "Person", "a", poster = "Items/a/Images/Primary"), movie.cast[0].asTitle())
        assertNull(movie.cast[1].asTitle())
        val person = JSONObject("""{"Id":"a","Name":"Ann","Type":"Person","Overview":"Bio",
            "PremiereDate":"1956-07-09T00:00:00.0000000Z","EndDate":null,"ProductionLocations":["Concord, California"]}""")
            .titleInfo(Title("Ann", "Person", "a"))
        assertEquals("Bio", person.title.overview)
        assertEquals("July 9, 1956", personDate("1956-07-09T00:00:00.0000000Z", Locale.US))
        assertEquals(listOf("Born ${person.born} in Concord, California"), personFacts(person))
        assertEquals("", person.died)
    }

    @Test fun personAndCollectionPagesQueryTheirTitlesInTheDesktopOrder() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            repeat(2) { server.enqueue(MockResponse().setBody("""{"Items":[${item("t", "Movie")}]}""")) }
            runBlocking {
                assertEquals("t", client.personTitles("p").single().id)
                client.collectionTitles("c")
            }
            val person = server.takeRequest().requestUrl!!
            assertEquals("p", person.queryParameter("personIds"))
            assertEquals("Descending", person.queryParameter("sortOrder"))
            val collection = server.takeRequest().requestUrl!!
            assertEquals("c", collection.queryParameter("parentId"))
            assertEquals("ProductionYear,PremiereDate,SortName", collection.queryParameter("sortBy"))
            assertEquals("Ascending", collection.queryParameter("sortOrder"))
        }
    }

    private fun played(id: String, at: String?, series: String? = null) =
        """{"Id":"$id","Name":"$id","Type":"${if (series == null) "Movie" else "Episode"}"""" +
            (series?.let { ""","SeriesId":"$it","SeriesName":"Show $it"""" } ?: "") +
            ""","UserData":{${at?.let { "\"LastPlayedDate\":\"$it\"" } ?: ""}}}"""

    @Test fun historyStopsAtTheFirstTitleNeverPlayed() {
        val page = historyPage(JSONObject("""{"Items":[${played("a", "2026-12-20T10:00:00.0000000Z")},
            ${played("b", null)},${played("c", "2026-12-19T10:00:00Z")}]}"""), 3)
        assertEquals(listOf("a"), page.played.map { it.title.id })
        assertFalse(page.more)
        val full = historyPage(JSONObject("""{"Items":[${played("a", "2026-12-20T10:00:00Z")}]}"""), 1)
        assertTrue(full.more)
    }

    @Test fun historyGroupsDaysAndRunsOfOneShow() {
        val utc = ZoneId.of("UTC")
        val page = historyPage(JSONObject("""{"Items":[
            ${played("e3", "2026-12-20T22:00:00Z", "s")},${played("e2", "2026-12-20T21:00:00Z", "s")},
            ${played("m", "2026-12-20T20:00:00Z")},${played("e1", "2026-12-20T19:00:00Z", "s")},
            ${played("old", "2026-12-19T09:00:00Z")},${played("older", "2025-11-13T09:00:00Z")}]}"""), 50)
        val days = historyDays(page.played, utc, LocalDate.of(2026, 12, 20), Locale.US)
        assertEquals(listOf("Today", "Yesterday", "Thu, Nov 13, 2025"), days.map { it.label })
        val today = days[0].entries
        assertEquals(listOf("s/e3", "m", "e1"), today.map { it.key })
        assertEquals("Show s  ·  2 episodes", today[0].card.name)
        assertEquals(Title("Show s", "Series", "s"), today[0].target)
        assertEquals(today[0].target.id, today[0].card.id)
        assertEquals("Series", today[0].card.kind)
        assertEquals("e1", today[2].target.id)
        assertEquals("Fri, Dec 4", playedDay(LocalDate.of(2026, 12, 4), LocalDate.of(2026, 12, 20), Locale.US))
    }

    @Test fun historyPagesThroughPlayedMoviesAndEpisodes() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            server.enqueue(MockResponse().setBody("""{"Items":[]}"""))
            runBlocking { client.history(48) }
            val url = server.takeRequest().requestUrl!!
            assertEquals("Movie,Episode", url.queryParameter("includeItemTypes"))
            assertEquals("DatePlayed", url.queryParameter("sortBy"))
            assertEquals("48", url.queryParameter("startIndex"))
        }
    }

    @Test fun browseAdvancesOverHiddenItemsAndStopsOnEmptyResponse() {
        val page = browsePage(JSONObject("""{"TotalRecordCount":5,"Items":[{"IsMissing":true},{"LocationType":"Virtual"}]}"""))
        assertTrue(page.items.isEmpty())
        assertEquals(2, page.nextOffset(0))
        assertEquals(4, page.nextOffset(2))
        assertNull(page.nextOffset(3))
        assertNull(Page(emptyList(), 5).nextOffset(2))
    }
}
