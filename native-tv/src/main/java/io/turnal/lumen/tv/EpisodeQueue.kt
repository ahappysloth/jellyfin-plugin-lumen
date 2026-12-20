package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.media3.common.Player
import androidx.tv.material3.Text
import kotlinx.coroutines.delay
import org.json.JSONObject

internal data class Segment(val type: String, val start: Long, val end: Long)
internal fun JSONObject.segments() = objects("Items").mapNotNull {
    val type = it.text("Type")
    val start = it.optLong("StartTicks", -10000) / 10000
    val end = it.optLong("EndTicks") / 10000
    if (type !in setOf("Intro", "Recap", "Outro") || start < 0 || start >= end) null
    else Segment(type, start, end)
}.sortedBy { it.start }

internal fun List<Title>.afterEpisode(id: String): Title? {
    val index = indexOfFirst { it.id == id }
    if (index < 0) return null
    val current = this[index]
    return drop(index + 1).firstOrNull { it.kind == "Episode" && it.id != id && it.id != null &&
        it.seriesId == current.seriesId && (it.seasonNumber > 0 || current.seasonNumber == 0) }
}

internal suspend fun Jellyfin.following(series: String, id: String): Title? =
    titles(request("Shows/$series/Episodes?isMissing=false&startItemId=$id&limit=12&enableUserData=true&fields=Overview"))
        .afterEpisode(id)

// Only negotiate the next URL. Opening it here would start a second decoder or server transcode.
internal class PreparedStream(val stream: Stream, private val options: Options, private val createdMs: Long) {
    fun usable(id: String?, requested: Options, nowMs: Long): Stream? =
        stream.takeIf { it.itemId == id && requested == options && nowMs - createdMs in 0L..120_000L }
}

internal class EpisodeStart(val metadata: JSONObject?, val quality: Quality, val prepared: PreparedStream?)

internal class EpisodeQueue {
    var prepareNext by mutableStateOf(false)
    var nextFocused by mutableStateOf(false)
    var next by mutableStateOf<Title?>(null)
    var markers by mutableStateOf(emptyList<Segment>())
    var dismissed by mutableStateOf(false)
    var skipped by mutableStateOf<Segment?>(null)
    var remaining by mutableLongStateOf(10_000)
    var credits by mutableStateOf(false)
    var advance by mutableStateOf(false)
}

internal fun creditsStart(duration: Long, markers: List<Segment>): Long? =
    markers.firstOrNull { it.type == "Outro" && it.end >= duration - 3000 && it.start < duration }?.start

internal fun upNextStart(duration: Long, markers: List<Segment>): Long =
    creditsStart(duration, markers) ?: maxOf(duration / 2, duration - 30_000,
        markers.filter { it.type == "Outro" && it.end < duration }.maxOfOrNull { it.end } ?: 0)

@Composable
internal fun EpisodeOverlay(player: Player, queue: EpisodeQueue, prefs: PlayerPreferences,
                            visible: Boolean, playNext: () -> Unit, content: @Composable () -> Unit) {
    var skip by remember { mutableStateOf<Segment?>(null) }
    var card by remember { mutableStateOf(false) }
    var seconds by remember { mutableIntStateOf(0) }
    var stay by remember { mutableStateOf(false) }
    val next = queue.next
    val autoplay = prefs.autoplay
    LaunchedEffect(visible, queue.markers, next, autoplay, queue.dismissed) {
        card = false
        skip = null
        if (queue.markers.isEmpty() && next == null) return@LaunchedEffect
        var last = 0L
        while (true) {
            val now = android.os.SystemClock.elapsedRealtime()
            val at = player.currentPosition
            val duration = player.duration
            val credits = duration > 0 && (creditsStart(duration, queue.markers) ?: Long.MAX_VALUE) <= at
            queue.credits = credits
            val show = !visible && player.isPlaying
            val promptAt = if (next != null && !queue.dismissed && duration > 0)
                upNextStart(duration, queue.markers) else null
            val upcoming = promptAt != null && at >= promptAt
            queue.prepareNext = autoplay && promptAt != null && at >= promptAt - 15_000
            card = show && upcoming
            skip = if (!show || upcoming || !player.isCurrentMediaItemSeekable) null else
                queue.markers.firstOrNull { at in it.start until it.end && it != queue.skipped }
            if (card && autoplay && credits) {
                if (last > 0) queue.remaining -= (now - last).coerceAtMost(500)
                if (queue.remaining <= 0) {
                    playNext()
                    return@LaunchedEffect
                }
                last = now
            } else last = 0
            if (!upcoming) queue.remaining = 10_000
            val tail = ((duration - at) / prefs.speed).toLong()
            seconds = ((minOf(if (credits) queue.remaining else Long.MAX_VALUE, tail) + 999) / 1000).toInt().coerceAtLeast(1)
            delay(200)
        }
    }
    fun dismiss() {
        if (card) { queue.dismissed = true; card = false }
        else { queue.skipped = skip; skip = null }
    }
    fun select() {
        if (card) {
            if (stay) dismiss() else playNext()
        } else skip?.let {
            player.seekTo(it.end.coerceAtMost(player.duration.takeIf { d -> d > 0 } ?: it.end))
            dismiss()
        }
    }
    val prompt = !visible && (card || skip != null)
    Box(Modifier.fillMaxSize().onPreviewKeyEvent {
        if (!prompt) return@onPreviewKeyEvent false
        val event = it.nativeKeyEvent
        when {
            event.handleSelect { select() } -> true
            event.keyCode == KeyEvent.KEYCODE_BACK -> {
                if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) dismiss()
                true
            }
            card && event.keyCode in listOf(KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_DPAD_RIGHT) -> {
                if (event.action == KeyEvent.ACTION_DOWN) stay = event.keyCode == KeyEvent.KEYCODE_DPAD_RIGHT
                true
            }
            else -> false
        }
    }) {
        content()
        BackHandler(enabled = prompt) { dismiss() }
        if (prompt) Column(Modifier.align(Alignment.BottomEnd).padding(end = Gutter, bottom = 32.dp)
            .widthIn(max = 380.dp).background(Ink.copy(.94f), RoundedCornerShape(14.dp)).padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)) {
            if (card && next != null) {
                Text(if (autoplay) "Next episode  ·  Playing in $seconds" else "Next episode", color = Muted, fontSize = 14.sp)
                Text(next.name, fontSize = 18.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    Control("Play now", !stay, playNext)
                    Control("Watch credits", stay, ::dismiss)
                }
            } else skip?.let { Control("Skip " + if (it.type == "Outro") "Credits" else it.type, true, ::select) }
        }
    }
}
