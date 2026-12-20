package io.turnal.lumen.tv

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class DetailActionsTest {
    @Test fun playableTitlesOpenOnPlayOrResumeAndKeepTheUsersCursor() {
        for (kind in listOf("Movie", "Series", "Episode")) {
            for (at in listOf(0L, 60_000L)) {
                val title = Title("Title", kind, "id", positionMs = at)
                val page = DetailPage(title)
                assertEquals(SectionRow.PLAY, page.row)
                val actions = detailActions(title.playable, at > 0, true, true, true, null)
                assertEquals(DetailAction.PLAY, actions.first())
                assertEquals(if (at > 0) "Resume" else "Play", actions.first().caption(title, at > 0, null))
                page.row = SectionRow.HEADER
                page.info = TitleInfo(title)
                assertEquals(SectionRow.HEADER, page.row)
            }
        }
        assertEquals(SectionRow.HEADER, DetailPage(Title("Missing", "Movie")).row)
        assertEquals(SectionRow.HEADER, DetailPage(Title("Person", "Person", "id")).row)
        assertEquals(SectionRow.PLAY, DetailPage(Title("Sample", "Movie"), demo = true).row)
    }

    @Test fun trailerSoundTogglesOnlyBetweenFullVolumeAndMute() {
        val sound = PreviewSound()
        assertEquals(1f, sound.level)
        assertEquals("Mute", sound.label)
        sound.toggle()
        assertEquals(0f, sound.level)
        assertEquals("Unmute", sound.label)
        sound.toggle()
        assertEquals(1f, sound.level)
    }

    @Test fun startOverAndTrailerOnlyAppearWhenApplicable() {
        val actions = detailActions(true, true, true, false, true, null)
        assertEquals(listOf(DetailAction.PLAY, DetailAction.RESTART, DetailAction.TRAILER,
            DetailAction.FAVORITE, DetailAction.WATCHED), actions)
        assertEquals(listOf(DetailAction.PLAY), detailActions(true, false, false, false, false, null))
        val pending = RequestOffer("movie", 99, "Requested", true, emptyList())
        assertTrue(detailActions(false, false, false, false, false, pending).isEmpty())
        assertFalse(pending.copy(state = "None", allowed = false).canRequest)
    }

    @Test fun movieRequestUsesSignedInSessionAndShowsApproval() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "tv", "test-user")
            val movie = RequestOffer("movie", 604, "None", true, emptyList())
            server.enqueue(MockResponse().setBody("""{"State":"Requested","NeedsApproval":true}"""))
            val result = runBlocking { client.submit(movie, emptySet()) }
            val request = server.takeRequest()
            assertEquals("POST", request.method)
            assertEquals("/media/Lumen/Requests", request.path)
            assertTrue(request.getHeader("Authorization")!!.contains("test-user"))
            val body = JSONObject(request.body.readUtf8())
            assertEquals("movie", body.getString("MediaType"))
            assertEquals(604, body.getInt("TmdbId"))
            assertTrue(body.isNull("Seasons"))
            assertEquals("Awaiting approval", result.status)
            assertFalse(result.canRequest)
        }
    }

    @Test fun onlyExplicitMissingSeasonsCanBeRequested() {
        val offer = JSONObject("""
            {"MediaType":"tv","TmdbId":92,"State":"PartlyAvailable","CanRequest":true,
             "Seasons":[{"Number":1,"State":"Available"},{"Number":2,"State":"Requested"},
                        {"Number":3,"State":"None"},{"Number":4,"State":"None"}]}
        """).requestOffer()!!
        assertEquals(setOf(3,4), offer.available)
        assertThrows(IllegalArgumentException::class.java) { offer.body(emptySet()) }
        assertThrows(IllegalArgumentException::class.java) { offer.body(setOf(1,2,3)) }
        assertEquals("[3,4]", offer.body(setOf(4,3)).getJSONArray("Seasons").toString())
        val response = JSONObject("""{"State":"Requested"}""")
        val after = offer.accepted(setOf(3), response)
        assertEquals("PartlyAvailable", after.state)
        assertEquals(setOf(4), after.available)
        assertFalse(after.accepted(setOf(4), response).canRequest)
    }

    @Test fun catalogSearchIsScopedAndDoesNotDuplicateLibraryTitles() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "tv")
            server.enqueue(MockResponse().setBody("""{"Enabled":true}"""))
            server.enqueue(MockResponse().setBody("""
                {"Results":[{"Title":"Film","MediaType":"movie","TmdbId":1,"JellyfinItemId":"s"},
                    {"Title":"Show","MediaType":"tv","TmdbId":2}]}
            """))
            val result = runBlocking { client.searchCatalog("A & B") }
            assertEquals("Show", result.single().name)
            assertEquals("/media/Lumen/Requests/Status", server.takeRequest().path)
            assertEquals("A & B", server.takeRequest().requestUrl!!.queryParameter("query"))
        }
    }

    @Test fun watchedAndFavoriteUseSeparateUserEndpoints() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "tv")
            repeat(2) { server.enqueue(MockResponse().setResponseCode(204)) }
            runBlocking {
                client.setFlag("abc", favorite = true, enabled = true)
                client.setFlag("def", favorite = false, enabled = false)
            }
            val add = server.takeRequest()
            assertEquals("POST", add.method)
            assertEquals("/media/UserFavoriteItems/abc", add.path)
            val remove = server.takeRequest()
            assertEquals("DELETE", remove.method)
            assertEquals("/media/UserPlayedItems/def", remove.path)
        }
    }
}
