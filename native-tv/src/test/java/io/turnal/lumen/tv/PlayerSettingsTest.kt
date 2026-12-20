package io.turnal.lumen.tv

import java.time.ZoneId
import java.util.Locale
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class PlayerSettingsTest {
    private val item = JSONObject("""
        {"Trickplay":{"abc123":{
            "160":{"Width":160,"Height":90,"TileWidth":10,"TileHeight":10,"ThumbnailCount":250,"Interval":10000},
            "320":{"Width":320,"Height":180,"TileWidth":10,"TileHeight":10,"ThumbnailCount":250,"Interval":10000},
            "640":{"Width":640,"Height":360,"TileWidth":5,"TileHeight":5,"ThumbnailCount":250,"Interval":10000}},
          "other":{"320":{"Width":320,"Height":134,"TileWidth":4,"TileHeight":4,"ThumbnailCount":9,"Interval":5000}}},
         "MediaSources":[
           {"Id":"other","Container":"mp4","Bitrate":900000,"MediaStreams":[
             {"Type":"Video","Index":0,"Codec":"h264","Width":640,"Height":360,"VideoRangeType":"SDR"}]},
           {"Id":"abc123","Container":"mkv","Bitrate":25000000,"MediaStreams":[
             {"Type":"Video","Index":0,"Codec":"hevc","Width":3840,"Height":2160,"BitRate":24100000,"VideoRange":"HDR","VideoRangeType":"DOVIWithHDR10"},
             {"Type":"Audio","Index":1,"Codec":"aac","Channels":2,"IsDefault":true},
             {"Type":"Audio","Index":2,"Codec":"eac3","Channels":6}]}]}
    """)

    @Test fun speedsAndSubtitleOffsetsReadPlainly() {
        assertEquals(listOf("0.5×", "0.75×", "Normal", "1.25×", "1.5×", "1.75×", "2×"), Speeds.map(::speedLabel))
        assertEquals("None", offsetLabel(0))
        assertEquals("+0.3 s", offsetLabel(300))
        assertEquals("−1.2 s", offsetLabel(-1200))
    }

    @Test fun subtitleOffsetMovesATenthAtATimeWithoutDriftAndStopsAtTheLimit() {
        var offset = 0L
        repeat(7) { offset = shiftOffset(offset, 1) }
        assertEquals(700, offset)
        repeat(9) { offset = shiftOffset(offset, -1) }
        assertEquals(-200, offset)
        assertEquals(200, shiftOffset(149, 1))
        assertEquals(30_000, shiftOffset(30_000, 1))
        assertEquals(-30_000, shiftOffset(-30_000, -1))
    }

    @Test fun clockAddsHoursOnlyWhenNeeded() {
        assertEquals("0:00", clock(-5))
        assertEquals("59:59", clock(3_599_999))
        assertEquals("1:02:03", clock(3_723_000))
    }

    @Test fun endTimeFollowsThePlaybackSpeedAndTheClockStyle() {
        val zone = ZoneId.of("UTC")
        val now = 20 * 3_600_000L + 30 * 60_000L
        assertEquals("9:30 PM", endsAt(now, 3_600_000, 1f, zone, false, Locale.US))
        assertEquals("21:00", endsAt(now, 3_600_000, 2f, zone, true, Locale.US))
        assertEquals("0:30", endsAt(now, 3_600_000, .25f, zone, true, Locale.US))
        assertEquals("20:30", endsAt(now, -1, 1f, zone, true, Locale.US))
    }

    @Test fun heldScrubbingSpeedsUp() {
        assertEquals(10_000, scrubStep(0))
        assertEquals(10_000, scrubStep(5))
        assertEquals(30_000, scrubStep(6))
        assertEquals(60_000, scrubStep(18))
    }

    @Test fun trickplayUsesThePlayingSourceAtTheWidestSizeUpTo320() {
        assertEquals(Trickplay(320, 180, 10, 10, 250, 10_000), trickplay(item, "abc123"))
        // Jellyfin writes the same id with and without dashes in different places.
        assertEquals(320, trickplay(item, "AB-C123")?.width)
        assertEquals(134, trickplay(item, "other")?.height)
        // A source Jellyfin lists under another id still gets the item's only set.
        val single = JSONObject().put("Trickplay", JSONObject().put("other", item.getJSONObject("Trickplay").getJSONObject("other")))
        assertEquals(134, trickplay(single, "missing")?.height)
        assertNull(trickplay(JSONObject(), "abc123"))
        assertNull(trickplay(null, null))
    }

    @Test fun trickplayFallsBackToTheNarrowestAndIgnoresBrokenEntries() {
        val wide = JSONObject("""{"Trickplay":{"a":{
            "0":{"Width":0,"Height":90,"TileWidth":10,"TileHeight":10,"ThumbnailCount":5,"Interval":1000},
            "960":{"Width":960,"Height":540,"TileWidth":2,"TileHeight":2,"ThumbnailCount":5,"Interval":1000},
            "640":{"Width":640,"Height":360,"TileWidth":2,"TileHeight":2,"ThumbnailCount":5,"Interval":1000}}}}""")
        assertEquals(640, trickplay(wide, "a")?.width)
        assertNull(trickplay(JSONObject("""{"Trickplay":{"a":{"320":{"Width":320}}}}"""), "a"))
    }

    @Test fun frameFindsTheTileAndTheCropAndStaysInRange() {
        val info = trickplay(item, "abc123")!!
        assertEquals(Frame(0, 0, 0), info.frame(-1))
        assertEquals(Frame(0, 0, 0), info.frame(9_999))
        assertEquals(Frame(0, 320 * 3, 180), info.frame(130_000))
        assertEquals(Frame(1, 0, 0), info.frame(1_000_000))
        assertEquals(Frame(2, 320 * 9, 180 * 4), info.frame(Long.MAX_VALUE))
    }

    @Test fun tilePathKeepsTheTokenOutOfTheAddress() {
        val info = trickplay(item, "abc123")!!
        assertEquals("Videos/item/Trickplay/320/2.jpg?mediaSourceId=abc123", info.tilePath("item", "abc123", 2))
        assertEquals("Videos/item/Trickplay/320/0.jpg", info.tilePath("item", null, 0))
    }

    @Test fun directPlayDescribesTheFileAndTheChosenAudio() {
        val info = playbackInfo(item, "abc123", false, 2,
            Playing(3840, 2160, "video/hevc", "HDR", audio = "audio/eac3", channels = 6)).toMap()
        assertEquals("Direct play", info["Playback"])
        assertEquals("3840×2160", info["Resolution"])
        assertEquals("HEVC Dolby Vision / HDR10", info["Video"])
        assertEquals("Dolby Digital+ 5.1", info["Audio"])
        assertEquals("24.1 Mbps", info["Bitrate"])
        assertEquals("MKV", info["Container"])
    }

    @Test fun transcodingShowsWhatPlaysBesideTheSource() {
        val info = playbackInfo(item, "abc123", true, null,
            Playing(1920, 1080, "video/avc", "SDR", 8_000_000, "audio/mp4a-latm", 2)).toMap()
        assertEquals("Transcoding (HLS)", info["Playback"])
        assertEquals("1920×1080 (source 3840×2160)", info["Resolution"])
        assertEquals("H.264 SDR (source HEVC Dolby Vision / HDR10)", info["Video"])
        assertEquals("AAC Stereo", info["Audio"])
        assertEquals("8.0 Mbps (source 24.1 Mbps)", info["Bitrate"])
        assertNull(info["Container"])
    }

    @Test fun infoWorksFromTheDecoderAloneOrTheItemAlone() {
        assertEquals(listOf("Playback" to "Direct", "Resolution" to "1280×720", "Video" to "H.264"),
            playbackInfo(null, null, null, null, Playing(1280, 720, "video/avc")))
        val file = playbackInfo(item, "other", false, null, Playing()).toMap()
        assertEquals("640×360", file["Resolution"])
        assertEquals("H.264 SDR", file["Video"])
        assertEquals("900 kbps", file["Bitrate"])
        assertNull(file["Audio"])
        assertEquals(listOf("Playback" to "Direct"), playbackInfo(null, null, null, null, Playing()))
    }
}
