package io.turnal.lumen.tv

import android.content.Context
import android.content.SharedPreferences
import android.os.Looper
import androidx.compose.runtime.*
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ForwardingRenderer
import androidx.media3.exoplayer.Renderer
import androidx.media3.exoplayer.text.TextOutput
import androidx.media3.ui.AspectRatioFrameLayout
import org.json.JSONObject

internal val LocalProfileSettings = staticCompositionLocalOf<SharedPreferences?> { null }

@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal class PlayerPreferences(private val storage: SharedPreferences?) {
    var speed by mutableFloatStateOf(1f)
    var resizeMode by mutableIntStateOf(AspectRatioFrameLayout.RESIZE_MODE_FIT)
    var offsetMs by mutableLongStateOf(0L)
    private var auto by mutableStateOf(storage?.getBoolean("autoplay", true) ?: true)
    var autoplay: Boolean
        get() = auto
        set(value) {
            auto = value
            storage?.edit()?.putBoolean("autoplay", value)?.apply()
        }
}

// Offset the text renderer's clock only. Video, audio, and progress keep the real timeline.
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal class CaptionRenderers(context: Context) : DefaultRenderersFactory(context) {
    @Volatile var delayMs = 0L
    override fun buildTextRenderers(context: Context, output: TextOutput, looper: Looper, mode: Int,
                                    out: ArrayList<Renderer>) {
        val start = out.size
        super.buildTextRenderers(context, output, looper, mode, out)
        for (i in start until out.size) {
            out[i] = object : ForwardingRenderer(out[i]) {
                override fun render(positionUs: Long, elapsedRealtimeUs: Long) {
                    super.render(positionUs - delayMs * 1000L, elapsedRealtimeUs)
                }
            }
        }
    }
}

internal fun JSONObject.mediaTracks(type: String) = objects("MediaStreams")
    .filter { it.text("Type") == type && it.optInt("Index", -1) >= 0 }.map {
        val index = it.getInt("Index")
        val language = it.text("Language").lowercase().takeUnless { lang -> lang == "und" }.orEmpty()
        Track(index, it.text("DisplayTitle").ifBlank { "$type $index" },
            it.optBoolean("IsTextSubtitleStream"), language, it.optBoolean("IsForced"), it.optBoolean("IsHearingImpaired"))
    }

// Track indexes change between episodes. Only reuse an identified language or an exact descriptive label.
internal fun Track.preference() = JSONObject().put("language", language).put("label", label)
    .put("forced", forced).put("sdh", sdh).toString()

internal fun List<Track>.matchPreference(saved: String?): Track? {
    val pref = saved?.let { runCatching { JSONObject(it) }.getOrNull() } ?: return null
    val lang = pref.text("language")
    val matches = filter { it.language == lang && it.forced == pref.optBoolean("forced") }
    return matches.firstOrNull { it.label == pref.text("label") && it.label.isNotBlank() &&
        !it.label.matches(Regex("(Subtitle|Audio) [0-9]+")) }
        ?: matches.firstOrNull { lang.isNotBlank() && it.sdh == pref.optBoolean("sdh") }
}

internal fun needsTrackMetadata(libraryItem: Boolean, defaults: TrackDefaults?, savedAudio: Boolean, savedSub: Boolean) =
    libraryItem && ((defaults != null && defaults.subtitles != "off") ||
        (defaults?.rememberAudio != false && savedAudio) || (defaults == null && savedSub))

// Jellyfin resolves language aliases, file defaults and remembered per-item audio. Only a
// deliberate per-series choice can override its audio index. A missing index leaves captions off.
internal fun initialTracks(metadata: JSONObject, defaults: TrackDefaults?, audio: String?, subtitle: String?): Options {
    val source = metadata.objects("MediaSources").firstOrNull() ?: metadata
    // Image subtitles require burn-in. Reserve that transcode for a deliberate selection in the player.
    val tracks = source.mediaTracks("Subtitle")
    val captions = tracks.filter { it.text }
    val sub = when (defaults?.subtitles) {
        "off" -> null
        null -> captions.matchPreference(subtitle)
        else -> {
            val chosen = tracks.firstOrNull { it.index == source.optInt("DefaultSubtitleStreamIndex", -1) }
            val preferred = chosen?.takeIf { it.text } ?: captions.firstOrNull {
                it.language.isNotBlank() && it.language == chosen?.language && it.forced == chosen.forced
            }
            if (defaults.subtitles != "default") preferred
            else if (subtitle == "off") null else captions.matchPreference(subtitle) ?: preferred
        }
    }
    return Options(audio = if (defaults?.rememberAudio == false) null
        else source.mediaTracks("Audio").matchPreference(audio)?.index, sub = sub)
}

internal fun SharedPreferences.saveTracks(series: String, stream: Stream, previous: Options, next: Options) {
    val changes = edit()
    if (next.audio != previous.audio) {
        changes.putString("audio.$series", stream.audio.find { it.index == next.audio }?.preference())
    }
    if (next.sub != previous.sub) changes.putString("sub.$series", next.sub?.preference() ?: "off")
    changes.apply()
}
