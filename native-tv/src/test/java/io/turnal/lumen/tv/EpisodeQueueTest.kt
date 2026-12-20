package io.turnal.lumen.tv

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class EpisodeQueueTest {
    @Test fun onlyEndCreditsStartAnEarlyCountdown() {
        val markers = JSONObject("""{"Items":[
          {"Type":"Outro","StartTicks":500000000,"EndTicks":600000000},
          {"Type":"Intro","StartTicks":0,"EndTicks":20000000},
          {"Type":"Recap","StartTicks":30000000,"EndTicks":40000000},
          {"Type":"Intro","StartTicks":100,"EndTicks":5},
          {"Type":"Other","StartTicks":0,"EndTicks":50000}]}""").segments()
        assertEquals(listOf("Intro", "Recap", "Outro"), markers.map { it.type })
        assertEquals(50_000L, upNextStart(61_000, markers))
        assertNull(creditsStart(70_000, markers))
        assertEquals(60_000L, upNextStart(70_000, markers))
        assertEquals(7_500L, upNextStart(15_000, emptyList()))
        assertEquals(570_000L, upNextStart(600_000, emptyList()))
    }

    @Test fun preparedStreamIsSpecificToTheEpisodeTracksQualityAndTimeWindow() {
        val stream = Stream("url", "ep2", "src", "session", false, emptyList(), emptyList(), 1, null, null)
        val options = Options(Quality.HD, audio = 1)
        val ready = PreparedStream(stream, options, 50)
        assertSame(stream, ready.usable("ep2", options, 100))
        assertNull(ready.usable("ep3", options, 100))
        assertNull(ready.usable("ep2", options.copy(quality = Quality.LOW), 100))
        assertNull(ready.usable("ep2", options.copy(audio = 2), 100))
        assertNull(ready.usable("ep2", options.copy(sub = Track(2, "English", true)), 100))
        assertNull(ready.usable("ep2", options, 120_051))
    }

    @Test fun acrossSeasonsSkipSpecialsAndNeverLoop() {
        val first = Title("Pilot", "Episode", "a", seriesId = "show", seasonNumber = 1)
        val special = first.copy(id = "s", seasonNumber = 0)
        val second = first.copy(id = "b", seasonNumber = 2)
        val entries = listOf(first, special, second)
        assertEquals(second, entries.afterEpisode("a"))
        assertNull(entries.afterEpisode("b"))
        assertNull(entries.afterEpisode("absent"))
        assertNull(listOf(first, first, second.copy(seriesId = "other")).afterEpisode("a"))
    }

    @Test fun nextLookupStartsAtThePlayingEpisode() {
        MockWebServer().use { server ->
            server.enqueue(MockResponse().setBody("""{"Items":[
                {"Type":"Episode","SeriesId":"s","Id":"a","Name":"A","ParentIndexNumber":1,"IndexNumber":1},
                {"Type":"Episode","SeriesId":"s","Id":"b","Name":"B","ParentIndexNumber":1,"IndexNumber":2}
            ]}"""))
            val client = Jellyfin(server.url("/test").toString(), "tv")
            val next = runBlocking { client.following("s","a") }
            assertEquals("b", next?.id)
            val url = server.takeRequest().requestUrl!!
            assertEquals("/test/Shows/s/Episodes", url.encodedPath)
            assertEquals("a", url.queryParameter("startItemId"))
        }
    }

    @Test fun rememberLanguageAndAccessibilityWithoutReusingTrackNumbers() {
        val english = Track(2, "English SDH", true, "eng", sdh = true)
        val list = listOf(Track(2, "Chinese", true, "zho"), Track(3, "English", true, "eng"),
            english.copy(index = 7, label = "English CC"))
        assertEquals(7, list.matchPreference(english.preference())?.index)
        assertNull(list.matchPreference(null))
        assertNull(list.matchPreference(english.copy(language = "fra").preference()))
        assertNull(list.matchPreference(english.copy(forced = true).preference()))
        assertNull(list.matchPreference("bad"))
    }

    @Test fun badgeLookupUsesBothCatalogAndLibraryIds() {
        val title = Title("A", "Movie", "123", catalogPath = "title/1")
        val request = MyRequest("a",title,"Downloading",35,59,0,0)
        val badges = listOf(request).badges()
        assertEquals(request, badges["title/1"])
        assertEquals(request, badges["123"])
        assertNull(badges["124"])
    }

    @Test fun limitLauncherSharingToInProgressTitles() {
        assertFalse(canContinue(0, 100))
        assertFalse(canContinue(1, -1))
        assertFalse(canContinue(100, 100))
        assertTrue(canContinue(42, 100))
    }
}
