package io.turnal.lumen.tv

import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale
import kotlin.math.abs
import kotlin.math.roundToLong
import org.json.JSONObject

internal val Speeds = listOf(.5f, .75f, 1f, 1.25f, 1.5f, 1.75f, 2f)

internal fun speedLabel(speed: Float) =
    if (speed == 1f) "Normal" else "%.2f".format(Locale.US, speed).trimEnd('0').trimEnd('.') + "×"

private const val OffsetStep = 100L
private const val OffsetLimit = 30_000L

/** One 0.1 s step later (positive) or earlier, kept on the 0.1 s grid. */
internal fun shiftOffset(ms: Long, steps: Int) =
    ((ms.toDouble() / OffsetStep).roundToLong() + steps).times(OffsetStep).coerceIn(-OffsetLimit, OffsetLimit)

internal fun offsetLabel(ms: Long) = when {
    ms == 0L -> "None"
    else -> "%s%.1f s".format(Locale.US, if (ms > 0) "+" else "−", abs(ms) / 1000.0)
}

internal fun clock(ms: Long): String {
    val seconds = ms.coerceAtLeast(0) / 1000
    return if (seconds >= 3600) "%d:%02d:%02d".format(seconds / 3600, seconds / 60 % 60, seconds % 60)
    else "%d:%02d".format(seconds / 60, seconds % 60)
}

/** The wall-clock time playback finishes at the current speed. */
internal fun endsAt(now: Long, remaining: Long, speed: Float, zone: ZoneId, hours24: Boolean,
                    locale: Locale = Locale.getDefault()): String {
    val end = now + (remaining.coerceAtLeast(0) / speed.coerceAtLeast(.1f)).toLong()
    return DateTimeFormatter.ofPattern(if (hours24) "H:mm" else "h:mm a", locale).format(Instant.ofEpochMilli(end).atZone(zone))
}

/** Held Left/Right moves further per repeat, so a long film is crossed quickly but a tap stays precise. */
internal fun scrubStep(repeat: Int) = when {
    repeat < 6 -> 10_000L
    repeat < 18 -> 30_000L
    else -> 60_000L
}

/** One resolution of Jellyfin's Trickplay tiles: a grid of thumbnails, one every [interval] ms. */
internal data class Trickplay(val width: Int, val height: Int, val columns: Int, val rows: Int, val count: Int, val interval: Long)

/** Which tile holds a thumbnail and its offset inside it, in the tile's nominal pixels. */
internal data class Frame(val tile: Int, val x: Int, val y: Int)

internal fun Trickplay.frame(ms: Long): Frame {
    val perTile = columns * rows
    val index = (ms.coerceAtLeast(0) / interval).coerceAtMost(count - 1L).toInt()
    val inTile = index % perTile
    return Frame(index / perTile, inTile % columns * width, inTile / columns * height)
}

private fun String.plain() = replace("-", "").lowercase()

/** Like the web player: the playing source's tiles, the widest up to 320 px, else the narrowest. */
internal fun trickplay(item: JSONObject?, sourceId: String?): Trickplay? {
    val sources = item?.optJSONObject("Trickplay") ?: return null
    val key = sources.keys().asSequence().toList().let { keys ->
        keys.firstOrNull { sourceId != null && it.plain() == sourceId.plain() } ?: keys.firstOrNull()
    } ?: return null
    val widths = sources.optJSONObject(key) ?: return null
    val all = widths.keys().asSequence().mapNotNull { widths.optJSONObject(it) }.map {
        Trickplay(it.optInt("Width"), it.optInt("Height"), it.optInt("TileWidth"), it.optInt("TileHeight"),
            it.optInt("ThumbnailCount"), it.optLong("Interval"))
    }.filter { it.width > 0 && it.height > 0 && it.columns > 0 && it.rows > 0 && it.count > 0 && it.interval > 0 }
        .sortedBy { it.width }.toList()
    return all.lastOrNull { it.width <= 320 } ?: all.firstOrNull()
}

/** Path below the server base. Auth stays in the HTTP header. */
internal fun Trickplay.tilePath(itemId: String, sourceId: String?, tile: Int) =
    "Videos/$itemId/Trickplay/$width/$tile.jpg" + (sourceId?.let { "?mediaSourceId=$it" } ?: "")

/** What the decoder reports for the stream on screen. Zero or null means unknown. */
internal data class Playing(
    val width: Int = 0, val height: Int = 0, val video: String? = null, val range: String? = null,
    val bitrate: Int = 0, val audio: String? = null, val channels: Int = 0,
)

private val Codecs = mapOf(
    "avc" to "H.264", "h264" to "H.264", "hevc" to "HEVC", "h265" to "HEVC", "av01" to "AV1", "av1" to "AV1",
    "vp9" to "VP9", "x-vnd.on2.vp9" to "VP9", "vp8" to "VP8", "mpeg2video" to "MPEG-2", "mpeg2" to "MPEG-2",
    "dolby-vision" to "Dolby Vision", "mp4a-latm" to "AAC", "aac" to "AAC", "ac3" to "Dolby Digital",
    "eac3" to "Dolby Digital+", "eac3-joc" to "Dolby Atmos", "truehd" to "Dolby TrueHD", "true-hd" to "Dolby TrueHD",
    "dts" to "DTS", "vnd.dts" to "DTS", "vnd.dts.hd" to "DTS-HD", "opus" to "Opus", "vorbis" to "Vorbis",
    "flac" to "FLAC", "mpeg" to "MP3", "mp3" to "MP3",
)

/** A display name for a Jellyfin codec (`hevc`) or a MIME type (`video/hevc`). */
internal fun codecLabel(value: String?): String {
    val name = value?.substringAfter('/')?.lowercase()?.trim().orEmpty()
    return Codecs[name] ?: name.uppercase()
}

private fun rangeLabel(stream: JSONObject): String {
    val type = stream.text("VideoRangeType")
    return when {
        type.startsWith("DOVIWith", true) -> "Dolby Vision / " + type.substring(8).replace("Plus", "+")
        type.startsWith("DOVI", true) -> "Dolby Vision"
        type.isNotBlank() && !type.equals("Unknown", true) -> type.replace("Plus", "+")
        else -> stream.text("VideoRange")
    }
}

private fun channelLabel(count: Int) = when (count) {
    0 -> ""
    1 -> "Mono"
    2 -> "Stereo"
    6 -> "5.1"
    8 -> "7.1"
    else -> "$count ch"
}

private fun mbps(bits: Long) = if (bits <= 0) "" else if (bits >= 1_000_000) "%.1f Mbps".format(Locale.US, bits / 1e6)
    else "${bits / 1000} kbps"

private fun words(vararg parts: String) = parts.filter { it.isNotBlank() }.joinToString(" ")

// The decoder's own figure comes first. The file's is added when a conversion changed it.
private fun both(actual: String, source: String) = when {
    actual.isBlank() -> source
    source.isBlank() || source.equals(actual, true) -> actual
    else -> "$actual (source $source)"
}

/**
 * Rows for the playback info panel. [transcode] is null when nothing was negotiated (a trailer or the offline sample).
 * [item] is the full Jellyfin item; without it only the decoder's figures are shown.
 */
internal fun playbackInfo(item: JSONObject?, sourceId: String?, transcode: Boolean?, audioIndex: Int?,
                          playing: Playing): List<Pair<String, String>> {
    val source = item?.objects("MediaSources")?.let { all -> all.firstOrNull { it.text("Id") == sourceId } ?: all.firstOrNull() }
    val streams = (source ?: item)?.objects("MediaStreams").orEmpty()
    val video = streams.firstOrNull { it.text("Type") == "Video" }
    val audio = streams.filter { it.text("Type") == "Audio" }.let { all ->
        all.firstOrNull { it.optInt("Index", -1) == audioIndex } ?: all.firstOrNull { it.optBoolean("IsDefault") } ?: all.firstOrNull()
    }
    fun size(width: Int, height: Int) = if (width > 0 && height > 0) "$width×$height" else ""
    val converted = transcode == true
    val sourceBits = video?.optLong("BitRate")?.takeIf { it > 0 } ?: source?.optLong("Bitrate") ?: 0
    return listOf(
        "Playback" to when (transcode) {
            true -> "Transcoding (HLS)"
            false -> "Direct play"
            null -> "Direct"
        },
        "Resolution" to both(size(playing.width, playing.height), size(video?.optInt("Width") ?: 0, video?.optInt("Height") ?: 0)),
        // The decoder only knows HDR from SDR. For an untouched stream the file's own range type says more.
        "Video" to video?.let { words(codecLabel(it.text("Codec")), rangeLabel(it)) }.orEmpty().let { file ->
            val same = playing.video == null || codecLabel(playing.video) == codecLabel(video?.text("Codec"))
            if (!converted && same && file.isNotBlank()) file else both(words(codecLabel(playing.video), playing.range.orEmpty()), file)
        },
        // A direct stream's audio is the file's own track, which Jellyfin describes better than the decoder.
        "Audio" to (audio?.let { words(codecLabel(it.text("Codec")), channelLabel(it.optInt("Channels"))) }.orEmpty()).let { file ->
            if (converted) both(words(codecLabel(playing.audio), channelLabel(playing.channels)), file)
            else file.ifBlank { words(codecLabel(playing.audio), channelLabel(playing.channels)) }
        },
        "Bitrate" to both(mbps(playing.bitrate.toLong()), mbps(sourceBits)),
        "Container" to if (converted) "" else source?.text("Container").orEmpty().uppercase(),
    ).filter { it.second.isNotBlank() }
}
