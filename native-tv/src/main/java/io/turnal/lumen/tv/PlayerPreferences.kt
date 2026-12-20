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

internal fun SharedPreferences.restoreTracks(series: String, metadata: JSONObject): Options {
    val source = metadata.objects("MediaSources").firstOrNull() ?: metadata
    return Options(audio = source.mediaTracks("Audio").matchPreference(getString("audio.$series", null))?.index,
        sub = source.mediaTracks("Subtitle").matchPreference(getString("sub.$series", null)))
}

internal fun SharedPreferences.saveTracks(series: String, stream: Stream, previous: Options, next: Options) {
    val changes = edit()
    if (next.audio != previous.audio) {
        changes.putString("audio.$series", stream.audio.find { it.index == next.audio }?.preference())
    }
    if (next.sub != previous.sub) changes.putString("sub.$series", next.sub?.preference())
    changes.apply()
}
