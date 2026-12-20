package io.turnal.lumen.tv

import android.view.KeyEvent
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class BrowseTest {
    @Test fun heldSelectOpensDetailsOnlyOnceOnRelease() {
        for (code in listOf(KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER)) {
            var opens = 0
            repeat(3) {
                assertTrue(handleSelect(code, KeyEvent.ACTION_DOWN, false) { opens++ })
                assertEquals(0, opens)
            }
            assertTrue(handleSelect(code, KeyEvent.ACTION_UP, false) { opens++ })
            assertEquals(1, opens)
        }
    }

    @Test fun canceledSelectAndArrowKeysNeverOpenDetails() {
        assertTrue(handleSelect(KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.ACTION_UP, true) { fail() })
        assertFalse(handleSelect(KeyEvent.KEYCODE_DPAD_RIGHT, KeyEvent.ACTION_DOWN, false) { fail() })
    }

    @Test fun onlyVisibleMovieAndSeriesLibrariesAppearInServerOrder() {
        val views = collections(JSONObject("""
            {"Items":[{"Id":"s","Name":"Shows","CollectionType":"tvshows"},
                      {"Id":"a","Name":"Albums","CollectionType":"music"},
                      {"Id":"m","Name":"Films","CollectionType":"movies"}]}
        """))
        assertEquals(listOf("Home", "Shows", "Films", "Favorites", "Search", "Account"),
            headerTabs(views).map { it.label })
        assertEquals(listOf("Home", "Shows", "Favorites", "Search", "Account"),
            headerTabs(views.take(1)).map { it.label })
    }

    @Test fun demoSearchAndLibraryFiltersAreIndependent() {
        assertEquals(2, samplePage(null, false, "  tIdAL ").total)
        assertEquals(1, samplePage(sampleCollections.first(), false, "Tidal").total)
        assertEquals(0, samplePage(null, true, "Tidal").total)
        assertTrue(samplePage(null, true, "").total > 0)
        assertTrue(sample.featured.size > 1)
    }

    @Test fun serverQueryScopesResultsAndEncodesSearchText() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            server.enqueue(MockResponse().setBody("""{"Items":[],"TotalRecordCount":36}"""))
            val result = runBlocking { client.browse(Collection("Shows", "Series", "s"), true, "A & B", 36) }
            assertEquals(36, result.total)
            val url = server.takeRequest().requestUrl!!
            assertEquals("/proxy/Items", url.encodedPath)
            assertEquals("s", url.queryParameter("parentId"))
            assertEquals("Series", url.queryParameter("includeItemTypes"))
            assertEquals("IsFavorite", url.queryParameter("filters"))
            assertEquals("A & B", url.queryParameter("searchTerm"))
            assertEquals("36", url.queryParameter("startIndex"))
        }
    }

    @Test fun seriesStartsWithResumeThenNextUpThenFirstRegularEpisode() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/proxy").toString(), "tv")
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse {
                    val url = request.requestUrl!!
                    val items = when (url.encodedPath) {
                        "/proxy/UserItems/Resume" -> if (url.queryParameter("parentId") == "started")
                            """{"Id":"r","Name":"Resume","Type":"Episode","UserData":{"PlaybackPositionTicks":12340000}}""" else ""
                        "/proxy/Shows/NextUp" -> if (url.queryParameter("seriesId") != "new")
                            """{"Id":"n","Name":"Next","Type":"Episode"}""" else ""
                        "/proxy/Shows/new/Episodes" -> """
                            {"Id":"extra","Name":"Bonus","Type":"Episode","ParentIndexNumber":0},
                            {"Id":"pilot","Name":"Pilot","Type":"Episode","ParentIndexNumber":1}"""
                        else -> return MockResponse().setResponseCode(404)
                    }
                    return MockResponse().setBody("""{"Items":[$items]}""")
                }
            }
            runBlocking {
                val resume = client.seriesTarget("started")!!
                assertEquals("r", resume.id)
                assertEquals(1234L, resume.positionMs)
                assertEquals("n", client.seriesTarget("caught-up")?.id)
                assertEquals("pilot", client.seriesTarget("new")?.id)
            }
        }
    }
}
