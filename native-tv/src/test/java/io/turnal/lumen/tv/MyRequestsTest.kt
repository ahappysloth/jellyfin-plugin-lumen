package io.turnal.lumen.tv

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class MyRequestsTest {
    private fun row(status: String, fields: String = "") = myRequests(JSONObject("""
        {"Requests":[{"Item":{"Key":"movie-42","Title":"Home","MediaType":"movie","TmdbId":42},
        "Status":"$status"$fields}]}
    """)).single()

    @Test fun mineUsesTheCurrentAccountAndLinksReadyItemsToJellyfin() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/media").toString(), "tv", "test-user")
            server.enqueue(MockResponse().setBody("""
                {"Requests":[{"Status":"Ready","Item":{"Key":"movie-42","MediaType":"movie",
                    "Title":"Home","TmdbId":42,"JellyfinItemId":"local"}}]}
            """))
            val item = runBlocking { client.mine() }.single()
            val request = server.takeRequest()
            assertEquals("GET", request.method)
            assertEquals("/media/Lumen/Requests/Mine", request.path)
            assertTrue(request.getHeader("Authorization")!!.contains("test-user"))
            assertEquals("local", item.title.id)
            assertTrue(item.title.playable)
            assertEquals("Lumen/Requests/Title/movie/42", row("Requested").title.catalogPath)
        }
    }

    @Test fun filtersMatchTheDesktopStatuses() {
        assertEquals("Pending", row("Requested").label)
        assertEquals("Waiting to download", row("Queued").detail)
        val processing = row("Processing")
        assertEquals(RequestFilter.DOWNLOADING, processing.filter)
        assertEquals("Downloading", processing.label)
        assertEquals("Adding to your library", processing.detail)
        for (status in listOf("Ready", "Declined", "Failed", "Queued", "Downloading")) {
            assertEquals(status, row(status).filter?.label)
        }
    }

    @Test fun progressOmitsMissingValuesAndPrefersEpisodeCounts() {
        assertEquals("75%  ·  < 1 min left", row("Downloading", ""","Percent":75.8,"SecondsLeft":45""").detail)
        assertEquals("2 of 8 episodes  ·  1 hr 0 min left",
            row("Downloading", ""","Percent":25,"EpisodesDone":2,"EpisodesTotal":8,"SecondsLeft":3599""").detail)
        assertEquals("", row("Downloading", ""","Percent":null,"SecondsLeft":null""").detail)
        assertEquals("1 day left", timeLeft(86400))
    }

    @Test fun pollOnlyWhileRequestsAreInFlight() {
        assertNull(refreshDelay(emptyList()))
        assertNull(refreshDelay(listOf(row("Declined"), row("Ready"), row("Failed"))))
        assertEquals(45000L, refreshDelay(listOf(row("Requested"), row("Queued"))))
        assertEquals(10000L, refreshDelay(listOf(row("Queued"), row("Processing"))))
        assertEquals(10000L, refreshDelay(listOf(row("Downloading"))))
    }
}
