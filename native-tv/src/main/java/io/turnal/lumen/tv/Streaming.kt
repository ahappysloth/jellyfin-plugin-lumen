package io.turnal.lumen.tv

import java.io.IOException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject

internal data class Track(val index: Int, val label: String, val text: Boolean = false,
                          val language: String = "", val forced: Boolean = false, val sdh: Boolean = false)

// Match the web player's bitrate ceilings. Jellyfin can keep the original resolution under the cap.
internal enum class Quality(val label: String, val mbps: Int, val minHeight: Int = 0) {
    AUTO("Automatic", 120), UHD("4K", 120, 1500), FULL_HD("1080p", 20, 1000), HD("720p", 6, 700),
    SD("480p", 3), LOW("360p", 1), COMPATIBILITY("Compatibility", 8);

    val detail get() = when (this) {
        AUTO -> ""
        COMPATIBILITY -> "H.264 · $mbps Mbps"
        else -> "$mbps Mbps"
    }
}

internal fun JSONObject.qualityHeight(): Int {
    val video = objects("MediaStreams").firstOrNull { it.text("Type") == "Video" } ?: return 0
    // Include the cropped letterbox area, e.g. 1920×804 is a 1080p source.
    return maxOf(video.optInt("Height"), (video.optInt("Width") * 9 + 8) / 16)
}

internal fun qualityChoices(height: Int, selected: Quality) =
    Quality.entries.filter { height <= 0 || it.minHeight <= height || it == selected }

internal data class Options(val quality: Quality = Quality.AUTO, val audio: Int? = null, val sub: Track? = null,
                            val fallback: Boolean = false, val convertAudio: Boolean = false) {
    val convertVideo get() = quality == Quality.COMPATIBILITY || fallback || sub?.text == false
    val forceHls get() = convertVideo || convertAudio
    val bitrate get() = minOf(quality.mbps, if (convertVideo) 8 else 120) * 1_000_000
}

internal fun Options.audioFallback(videoMime: String?): Options =
    if (videoMime == androidx.media3.common.MimeTypes.VIDEO_H264) copy(convertAudio = true)
    else copy(fallback = true, convertAudio = false)

internal fun missingRenderer(video: Boolean, hasAudio: Boolean, audio: List<Boolean>, requested: Int): Boolean =
    !video || (hasAudio && (if (requested >= 0) audio.getOrNull(requested) != true else true !in audio))

internal data class Stream(
    val url: String, val itemId: String, val sourceId: String, val session: String,
    val transcode: Boolean, val audio: List<Track>, val subtitles: List<Track>,
    val audioIndex: Int?, val sub: Track?, val captionUrl: String?, val sourceHeight: Int = 0
)

private fun profile(bitrate: Int) = JSONObject("""
    {"Name":"Lumen TV","MaxStreamingBitrate":$bitrate,"MaxStaticBitrate":$bitrate,
     "DirectPlayProfiles":[{"Type":"Video","Container":"mp4,mkv,webm,mov,m4v",
        "VideoCodec":"h264,hevc,vp9,av1","AudioCodec":"aac,ac3,eac3,mp3,opus,vorbis,flac"}],
     "TranscodingProfiles":[{"Type":"Video","Container":"ts","VideoCodec":"h264","AudioCodec":"aac",
        "Protocol":"hls","Context":"Streaming","MaxAudioChannels":"2","MinSegments":1,"SegmentLength":4}],
     "SubtitleProfiles":[{"Format":"vtt","Method":"External"},{"Format":"srt","Method":"External"}]}
""")

internal fun playbackRequest(options: Options): JSONObject {
    val burn = options.sub?.text == false
    val force = options.forceHls
    return JSONObject().apply {
        put("DeviceProfile", profile(options.bitrate))
        put("EnableDirectPlay", !force)
        put("EnableDirectStream", !force)
        put("EnableTranscoding", true)
        put("AllowVideoStreamCopy", !options.convertVideo)
        put("AllowAudioStreamCopy", !force)
        put("MaxStreamingBitrate", options.bitrate)
        options.audio?.let { put("AudioStreamIndex", it) }
        put("SubtitleStreamIndex", if (burn) options.sub!!.index else -1)
        put("AlwaysBurnInSubtitleWhenTranscoding", burn)
    }
}

// Auth goes in our HTTP header. Jellyfin can include a redundant API key in its generated playlist URL.
internal fun playlist(base: String, path: String): String {
    require(path.startsWith("/") && !path.startsWith("//"))
    val prefix = base.toHttpUrl().encodedPath.trimEnd('/')
    val url = (base + if (path.startsWith("$prefix/")) path.removePrefix(prefix) else path).toHttpUrl()
    require(url.toString().startsWith("$base/"))
    val builder = url.newBuilder()
    url.queryParameterNames.filter { it.equals("ApiKey", true) || it.equals("api_key", true) }
        .forEach { builder.removeAllQueryParameters(it) }
    return builder.build().toString()
}

internal suspend fun Jellyfin.negotiate(id: String, options: Options): Stream {
    val result = request("Items/$id/PlaybackInfo", playbackRequest(options))
    val source = result.getJSONArray("MediaSources").getJSONObject(0)
    val sourceId = source.getString("Id")
    val hls = options.forceHls || !source.optBoolean("SupportsDirectPlay")
    val url = if (hls) playlist(base, source.getString("TranscodingUrl"))
        else stream(id) + "&mediaSourceId=$sourceId"
    val audio = source.mediaTracks("Audio")
    val caption = options.sub?.takeIf { it.text }?.let {
        "$base/Videos/$id/$sourceId/Subtitles/${it.index}/Stream.vtt"
    }
    return Stream(url, id, sourceId, result.getString("PlaySessionId"), hls, audio, source.mediaTracks("Subtitle"),
        options.audio ?: audio.find { it.index == source.optInt("DefaultAudioStreamIndex", -1) }?.index
            ?: audio.firstOrNull()?.index, options.sub, caption, source.qualityHeight())
}

internal enum class Event(val path: String) { START(""), UPDATE("/Progress"), STOP("/Stopped") }

internal fun Stream.reportBody(position: Long, paused: Boolean, failed: Boolean) = JSONObject().apply {
    put("ItemId", itemId)
    put("MediaSourceId", sourceId)
    put("PlaySessionId", session)
    put("PlayMethod", if (transcode) "Transcode" else "DirectPlay")
    put("CanSeek", true)
    put("IsPaused", paused)
    put("Failed", failed)
    put("PositionTicks", position.coerceAtLeast(0) * 10_000L)
    put("SubtitleStreamIndex", sub?.index ?: -1)
    audioIndex?.let { put("AudioStreamIndex", it) }
}

// A stopped event must survive disposal of the screen and follow every queued progress update.
@OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
private val reports = CoroutineScope(Dispatchers.IO.limitedParallelism(1))

internal fun Jellyfin.report(stream: Stream, event: Event, position: Long, paused: Boolean, failed: Boolean = false) {
    val body = stream.reportBody(position, paused, failed)
    val pending = if (event == Event.STOP || paused) stopping(stream) else null
    reports.launch {
        val request = Request.Builder().url("$base/Sessions/Playing${event.path}")
            .post(body.toString().toRequestBody("application/json".toMediaType())).build()
        var delivered = false
        try {
            http.newCall(request).execute().use {
                delivered = it.isSuccessful
                if (!it.isSuccessful) android.util.Log.w("LumenTV", "Progress response ${it.code}")
            }
        } catch (_: IOException) {
            android.util.Log.w("LumenTV", "Could not send playback status")
        } finally {
            if (pending != null) stopped(stream, pending, delivered)
        }
    }
}
