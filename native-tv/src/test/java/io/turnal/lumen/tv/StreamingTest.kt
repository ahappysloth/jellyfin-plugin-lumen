package io.turnal.lumen.tv

import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.SeekPoint
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.TimeUnit

class StreamingTest {
    @Test fun resumeRetriesOnlyWhenTheFirstMatroskaFrameIsFarAhead() {
        val startup = PlaybackStartup(false)
        startup.firstTimestamp(31, "video/x-matroska")
        assertFalse(startup.lateMatroskaFrame)
        startup.firstTimestamp(4091, "video/mp4")
        assertFalse(startup.lateMatroskaFrame)
        startup.firstTimestamp(4091, "video/x-matroska")
        assertTrue(startup.lateMatroskaFrame)
    }

    @Test fun prerollRetriesOnceAndPreservesPauseWithoutReusingOldReadiness() {
        val first = PlaybackStartup(false)
        first.ready(true)
        first.pause()
        first.firstTimestamp(4091, "video/x-matroska")
        val next = requireNotNull(first.earlierCue())
        assertTrue(next.stayPaused)
        next.frame()
        assertFalse(next.canStart)
        next.ready(true)
        assertTrue(next.canStart)
        next.firstTimestamp(4091, "video/x-matroska")
        assertNull(next.earlierCue())
    }

    @Test fun prerollReadsAnEarlierClusterOnlyAtTheResumePoint() {
        val cues = object : SeekMap {
            override fun isSeekable() = true
            override fun getDurationUs() = 20_000_000L
            override fun getSeekPoints(timeUs: Long): SeekMap.SeekPoints {
                val cue = timeUs / 6_000_000
                return SeekMap.SeekPoints(SeekPoint(cue * 6_000_000, cue * 1000))
            }
        }
        val retry = ResumeSeekMap(cues, 7_909_000)
        assertEquals(1000L, cues.getSeekPoints(7_909_000).first.position)
        assertEquals(0L, retry.getSeekPoints(7_909_000).first.position)
        assertEquals(1000L, retry.getSeekPoints(8_000_000).first.position)
        assertEquals(0L, ResumeSeekMap(cues, 500_000).getSeekPoints(500_000).first.position)
    }

    @Test fun readyAudioWaitsForVideoAndAFirstFrameWaitsForBuffering() {
        val audioFirst = PlaybackStartup(false)
        audioFirst.ready(true)
        assertFalse(audioFirst.canStart)
        audioFirst.frame()
        assertTrue(audioFirst.canStart)
        assertFalse(audioFirst.stayPaused)

        val videoFirst = PlaybackStartup(false)
        videoFirst.frame()
        assertFalse(videoFirst.canStart)
        videoFirst.ready(true)
        assertTrue(videoFirst.canStart)
    }

    @Test fun rebufferingAndLeavingTheAppDuringStartupDoNotStartAudio() {
        val startup = PlaybackStartup(false)
        startup.ready(true)
        startup.ready(false)
        startup.frame()
        assertFalse(startup.canStart)
        startup.pause()
        startup.ready(true)
        assertTrue(startup.canStart)
        assertTrue(startup.stayPaused)
        assertTrue(PlaybackStartup(true).stayPaused)
    }

    @Test fun audioOnlyTrailerCannotSatisfyFirstFrameGate() {
        assertTrue(missingRenderer(false, false, listOf(true), -1))
        assertFalse(missingRenderer(true, false, emptyList(), -1))
    }

    @Test fun persistentTimestampGapStillAllowsDirectPlayback() {
        val retry = PlaybackStartup(false, preroll = true)
        retry.firstTimestamp(4091, "video/x-matroska")
        assertNull(retry.earlierCue())
        retry.frame()
        retry.ready(true)
        assertTrue(retry.canStart)
    }

    @Test fun audioOnlyPlaybackAndUnavailableTracksNeedFallback() {
        assertTrue(missingRenderer(false, true, listOf(true), 0))
        assertTrue(missingRenderer(true, true, listOf(true, false), 1))
        assertFalse(missingRenderer(true, true, listOf(false, true), 1))
        assertFalse(missingRenderer(true, false, emptyList(), -1))
        assertFalse(missingRenderer(true, true, listOf(true), -1))
    }

    @Test fun nextEpisodeLookupWaitsForQueuedStops() = runBlocking {
        val client = Jellyfin("https://example.com", "tv")
        val stream = Stream("", "a", "a", "session", false, emptyList(), emptyList(), null, null, null)
        val pending = client.stopping(stream)
        val stop = client.stopping(stream)
        client.stopped(stream, pending, delivered = true)
        val lookup = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { client.awaitStops() }
        assertFalse(lookup.isCompleted)
        client.stopped(stream, stop, delivered = true)
        kotlinx.coroutines.withTimeout(1000) { lookup.await() }
    }

    @Test fun failedStopKeepsLocalResumePointUntilASuccessfulReport() {
        val client = Jellyfin("https://example.com", "tv")
        val title = Title("Film", "Movie", "a", positionMs = 10000)
        val stream = Stream("", "a", "a", "session", false, emptyList(), emptyList(), null, null, null)
        client.savePosition("a", 30000)
        client.stopped(stream, client.stopping(stream), delivered = false)
        client.reconcile(title)
        assertEquals(30000L, client.resumePosition(title))
        client.stopped(stream, client.stopping(stream), delivered = true)
        client.reconcile(title)
        assertEquals(10000L, client.resumePosition(title))
    }

    @Test fun newerServerProgressWinsAfterTheStopReportFinishes() {
        val client = Jellyfin("https://example.com", "tv")
        val title = Title("Film", "Movie", "a", positionMs = 30000)
        val stream = Stream("", "a", "a", "session", false, emptyList(), emptyList(), null, null, null)
        client.savePosition("a", 10000)
        val pending = client.stopping(stream)
        client.reconcile(title)
        assertEquals(10000L, client.resumePosition(title))
        client.stopped(stream, pending, delivered = true)
        client.reconcile(title)
        assertEquals(30000L, client.resumePosition(title))
    }

    @Test fun directPlaybackStartsWithSubtitlesDisabled() {
        val data = playbackRequest(Options())
        assertTrue(data.getBoolean("EnableDirectPlay"))
        assertTrue(data.getBoolean("EnableTranscoding"))
        assertEquals(-1, data.getInt("SubtitleStreamIndex"))
        assertFalse(data.getBoolean("AlwaysBurnInSubtitleWhenTranscoding"))
    }

    @Test fun presetsSetBothServerLimitsAndAllowDirectPlayUnderTheCap() {
        val limits = listOf(120, 120, 20, 6, 3, 1, 8)
        assertEquals(limits, Quality.entries.map { it.mbps })
        for (quality in Quality.entries) {
            val body = playbackRequest(Options(quality, audio = 3, sub = Track(5, "French", true)))
            val profile = body.getJSONObject("DeviceProfile")
            val limit = quality.mbps * 1_000_000
            assertEquals(limit, body.getInt("MaxStreamingBitrate"))
            assertEquals(limit, profile.getInt("MaxStreamingBitrate"))
            assertEquals(limit, profile.getInt("MaxStaticBitrate"))
            assertEquals(quality != Quality.COMPATIBILITY, body.getBoolean("EnableDirectPlay"))
            assertEquals(3, body.getInt("AudioStreamIndex"))
        }
    }

    @Test fun audioFallbackAllowsVideoCopyAndRespectsQuality() {
        val options = Options().audioFallback("video/avc")
        for (mime in listOf("video/hevc", "video/av01", null)) {
            val fallback = Options().audioFallback(mime)
            assertTrue(fallback.convertVideo)
            assertTrue(fallback.bitrate <= 8_000_000)
        }
        val request = playbackRequest(options)
        assertFalse(request.getBoolean("EnableDirectPlay"))
        assertFalse(request.getBoolean("AllowAudioStreamCopy"))
        assertTrue(request.getBoolean("AllowVideoStreamCopy"))
        assertEquals(Options().bitrate, options.bitrate)
        assertFalse(playbackRequest(options.copy(quality = Quality.COMPATIBILITY)).getBoolean("AllowVideoStreamCopy"))
    }

    @Test fun fallbackAndBurnInNeverRaiseTheSelectedCap() {
        for (options in listOf(Options(Quality.LOW, fallback = true), Options(Quality.LOW, sub = Track(4, "PGS")))) {
            val body = playbackRequest(options)
            assertFalse(body.getBoolean("EnableDirectPlay"))
            assertEquals(1_000_000, body.getInt("MaxStreamingBitrate"))
        }
    }

    @Test fun qualityUsesUncroppedSourceClassAndKeepsSelectedCapAcrossEpisodes() {
        fun height(w: Int, h: Int) = JSONObject("""{"MediaStreams":[{"Type":"Audio"},
            {"Type":"Video","Width":$w,"Height":$h}]}""").qualityHeight()
        assertEquals(1080, height(1920,804))
        assertEquals(2160, height(3840,1600))
        assertEquals(720, height(1280,536))
        assertEquals(Quality.entries, qualityChoices(0, Quality.AUTO))
        assertFalse(Quality.UHD in qualityChoices(1080, Quality.AUTO))
        assertTrue(Quality.FULL_HD in qualityChoices(720, Quality.FULL_HD))
        assertEquals(listOf(Quality.AUTO, Quality.SD, Quality.LOW, Quality.COMPATIBILITY), qualityChoices(480, Quality.AUTO))
    }

    @Test fun burnImageSubtitlesAndHonorTheSelectedAudio() {
        val data = playbackRequest(Options(audio = 5, sub = Track(3, "French PGS")))
        assertFalse(data.getBoolean("EnableDirectPlay"))
        assertFalse(data.getBoolean("AllowVideoStreamCopy"))
        assertTrue(data.getBoolean("AlwaysBurnInSubtitleWhenTranscoding"))
        assertEquals(3, data.getInt("SubtitleStreamIndex"))
        assertEquals(5, data.getInt("AudioStreamIndex"))
    }

    @Test fun playlistUsesTheProxyPrefixJustOnceAndDiscardsKeyParameters() {
        val base = "https://example.test/jellyfin"
        val expected = "$base/videos/id/master.m3u8?x=2"
        assertEquals(expected, playlist(base, "/videos/id/master.m3u8?ApiKey=unused&x=2"))
        assertEquals(expected, playlist(base, "/jellyfin/videos/id/master.m3u8?x=2&api_key=unused"))
        assertThrows(IllegalArgumentException::class.java) { playlist(base, "//example.test/else") }
        assertThrows(IllegalArgumentException::class.java) { playlist(base, "/../else") }
    }

    @Test fun negotiatedHlsHasServerTrackIdsAndReportsProgressInOrder() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/root").toString(), "tv")
            server.enqueue(MockResponse().setBody("""
              {"PlaySessionId":"session","MediaSources":[{"Id":"src","SupportsDirectPlay":false,
                "TranscodingUrl":"/videos/id/master.m3u8?ApiKey=ignore","MediaStreams":[
                {"Type":"Audio","DisplayTitle":"Spanish","Index":4},
                {"Type":"Subtitle","DisplayTitle":"English","Index":7,"IsTextSubtitleStream":true}]}]}
            """))
            val options = Options(Quality.COMPATIBILITY, 4, Track(7, "English", true))
            val stream = runBlocking { client.negotiate("item", options) }
            assertEquals("/root/Items/item/PlaybackInfo", server.takeRequest().path)
            assertTrue(stream.transcode)
            assertEquals(server.url("/root/videos/id/master.m3u8").toString(), stream.url)
            assertEquals(server.url("/root/Videos/item/src/Subtitles/7/Stream.vtt").toString(), stream.captionUrl)
            assertEquals(listOf(options.sub), stream.subtitles)
            Event.entries.forEach { _ -> server.enqueue(MockResponse().setResponseCode(204)) }
            Event.entries.forEachIndexed { index, event -> client.report(stream, event, index * 1234L, index == 1) }
            Event.entries.forEachIndexed { index, event ->
                val request = requireNotNull(server.takeRequest(3, TimeUnit.SECONDS))
                assertEquals("/root/Sessions/Playing" + event.path, request.path)
                val body = JSONObject(request.body.readUtf8())
                assertEquals(12340000L * index, body.getLong("PositionTicks"))
                assertEquals("session", body.getString("PlaySessionId"))
                assertEquals("Transcode", body.getString("PlayMethod"))
                assertEquals(4, body.getInt("AudioStreamIndex"))
                assertEquals(7, body.getInt("SubtitleStreamIndex"))
                assertEquals(index == 1, body.getBoolean("IsPaused"))
            }
        }
    }

    @Test fun localTrailerWinsAndUnrecognizedOnlineSourcesAreIgnored() {
        fun trailer(extra: String) = parseHome(JSONObject("""
            {"Hero":[{"Item":{"Id":"id","Type":"Movie","Name":"Film"},$extra}]}
        """)).featured.single().trailer
        val remote = "https://imdb-video.media-imdb.com/movie.mp4"
        assertEquals(Trailer(localId = "clip"), trailer(""""TrailerItemId":"clip","TrailerImdbUrl":"$remote""""))
        assertEquals(Trailer(remote = remote), trailer(""""TrailerImdbUrl":"$remote""""))
        assertNull(trailer(""""TrailerImdbUrl":"https://example.test/file.mp4""""))
    }

    @Test fun selectedSeasonSortAndFiltersReachJellyfin() {
        MockWebServer().use { server ->
            val client = Jellyfin(server.url("/root").toString(), "tv")
            server.enqueue(MockResponse().setBody("""{"Items":[],"TotalRecordCount":0}"""))
            server.enqueue(MockResponse().setBody("""{"Items":[{"Id":"e","Name":"Pilot","Type":"Episode","IndexNumber":3}]}"""))
            runBlocking {
                client.browse(null, true, "", 0, Sort.NEW, Filter.STARTED)
                assertEquals(3, client.episodesOf("show", "season").single().number)
            }
            val url = server.takeRequest().requestUrl!!
            assertEquals("IsFavorite,IsResumable", url.queryParameter("filters"))
            assertEquals("DateCreated", url.queryParameter("sortBy"))
            assertEquals("Descending", url.queryParameter("sortOrder"))
            val episodes = server.takeRequest().requestUrl!!
            assertEquals("season", episodes.queryParameter("seasonId"))
            assertEquals("false", episodes.queryParameter("isMissing"))
        }
    }
}
