package io.turnal.lumen.tv

import kotlinx.coroutines.async
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class TrackDefaultsTest {
    private val metadata = JSONObject("""{"MediaSources":[{"DefaultSubtitleStreamIndex":4,"MediaStreams":[
        {"Index":1,"Type":"Audio","Language":"jpn","IsDefault":true},
        {"Index":2,"Type":"Audio","Language":"eng"},
        {"Index":3,"Type":"Subtitle","Language":"zho","IsDefault":true,"IsTextSubtitleStream":true},
        {"Index":4,"Type":"Subtitle","Language":"eng","IsTextSubtitleStream":true}]}]}""")
    private val defaults = TrackDefaults("eng", "eng", true)
    private val oldAudio = Track(8, "Japanese", language = "jpn").preference()
    private val oldSub = Track(9, "Chinese", language = "zho").preference()

    @Test fun patchOnlyEditedPreferences() {
        val current = TrackDefaults.read(JSONObject("""{"Audio":"eng","RememberAudio":true}"""))
        assertEquals("""{"Subtitles":"off"}""", current.copy(subtitles = "off").changes(current).toString())
        assertEquals("""{"RememberAudio":false}""", current.copy(rememberAudio = false).changes(current).toString())
        assertEquals(0, current.changes(current).length())
    }

    @Test fun useServerIndexUnlessOffAndRespectRememberAudio() {
        val tracks = initialTracks(metadata, defaults, oldAudio, oldSub)
        assertEquals(4, tracks.sub?.index)
        assertTrue(tracks.sub!!.text)
        assertEquals(1, tracks.audio)
        val off = initialTracks(metadata, defaults.copy(subtitles = "off", rememberAudio = false), oldAudio, oldSub)
        assertNull(off.sub)
        assertNull(off.audio)
        assertNull(initialTracks(JSONObject(), defaults, null, null).sub)
        assertEquals(3, initialTracks(metadata, null, oldAudio, oldSub).sub?.index)
    }

    @Test fun clipsNeverWaitForMetadataEvenWithSavedChoices() {
        assertFalse(needsTrackMetadata(false, defaults, true, true))
        assertFalse(needsTrackMetadata(false, defaults.copy(subtitles = "default"), false, false))
        assertTrue(needsTrackMetadata(true, defaults, false, false))
        assertFalse(needsTrackMetadata(true, defaults.copy(subtitles = "off"), false, true))
    }

    @Test fun neverAutomaticallyBurnInAnImageTrack() {
        val source = metadata.getJSONArray("MediaSources").getJSONObject(0)
        source.getJSONArray("MediaStreams").getJSONObject(3).put("IsTextSubtitleStream", false)
        assertNull(initialTracks(metadata, defaults, null, null).sub)
        assertNull(initialTracks(metadata, null, null, Track(4, "English", language = "eng").preference()).sub)
        assertTrue(Options(sub = source.mediaTracks("Subtitle").last()).convertVideo)
        val text = source.getJSONArray("MediaStreams").getJSONObject(2).put("Language", "eng")
        assertEquals(3, initialTracks(metadata, defaults, null, null).sub?.index)
        text.put("IsForced", true)
        assertNull(initialTracks(metadata, defaults, null, null).sub)
    }

    @Test fun rememberPerShowCaptionsOnlyWithJellyfinDefault() {
        val auto = defaults.copy(subtitles = "default")
        assertEquals(3, initialTracks(metadata, auto, null, oldSub).sub?.index)
        assertNull(initialTracks(metadata, auto, null, "off").sub)
        assertEquals(4, initialTracks(metadata, auto, null, null).sub?.index)
    }

    @Test fun playbackAwaitsColdProfileRefresh() = kotlinx.coroutines.runBlocking {
        okhttp3.mockwebserver.MockWebServer().use { server ->
            server.enqueue(okhttp3.mockwebserver.MockResponse().setBodyDelay(1600, java.util.concurrent.TimeUnit.MILLISECONDS).setBody("""{"Audio":"eng","Subtitles":"off","RememberAudio":false}"""))
            val client = Jellyfin(server.url("/").toString(), "tv")
            val refresh = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { client.playbackDefaults(refresh = true) }
            val playback = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { client.playbackDefaults() }
            assertFalse(playback.isCompleted)
            refresh.await()
            assertEquals(TrackDefaults("eng", "off", false), playback.await())
            assertEquals(1, server.requestCount)
        }
    }

    @Test fun stalledProfileDoesNotReviveLocalPicksOrPreventLaterRetry() = kotlinx.coroutines.runBlocking {
        okhttp3.mockwebserver.MockWebServer().use { server ->
            server.enqueue(okhttp3.mockwebserver.MockResponse().setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.NO_RESPONSE))
            server.enqueue(okhttp3.mockwebserver.MockResponse().setBody("""{"Audio":"eng","Subtitles":"eng","RememberAudio":true}"""))
            val client = Jellyfin(server.url("/").toString(), "tv")
            val fallback = kotlinx.coroutines.withTimeout(5000) { client.playbackDefaults() }
            assertEquals(Options(), initialTracks(metadata, fallback, oldAudio, oldSub))
            assertEquals(defaults, client.playbackDefaults())
            assertEquals(2, server.requestCount)
        }
    }

    @Test fun oldPluginKeepsLocalFallbackAndAvoidsPerItemRequests() = kotlinx.coroutines.runBlocking {
        okhttp3.mockwebserver.MockWebServer().use { server ->
            server.enqueue(okhttp3.mockwebserver.MockResponse().setResponseCode(404))
            val client = Jellyfin(server.url("/").toString(), "tv")
            repeat(2) { assertNull(client.playbackDefaults()) }
            assertEquals(1, server.requestCount)
        }
    }
}
