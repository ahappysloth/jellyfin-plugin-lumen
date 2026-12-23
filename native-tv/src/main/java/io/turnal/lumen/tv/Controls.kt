@file:androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)

package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.media3.common.C
import androidx.media3.common.MimeTypes
import androidx.media3.common.Player
import androidx.media3.ui.AspectRatioFrameLayout
import androidx.tv.material3.Text
import java.time.ZoneId
import kotlinx.coroutines.delay
import org.json.JSONObject

private enum class Panel(val title: String, val parent: Panel? = null) {
    SETTINGS("Options"), TRACKS("Audio & subtitles"),
    AUDIO("Audio", TRACKS), SUBTITLES("Subtitles", TRACKS),
    QUALITY("Quality", SETTINGS), SPEED("Speed", SETTINGS), ASPECT("Aspect ratio", SETTINGS),
    TIMING("Subtitle timing", SETTINGS), INFO("Playback info", SETTINGS)
}

private class Entry(val label: String, val value: String = "", val checked: Boolean = false,
                    val opens: Panel? = null, val act: (() -> Unit)? = null)

private val Aspects = listOf("Fit" to AspectRatioFrameLayout.RESIZE_MODE_FIT,
    "Zoom" to AspectRatioFrameLayout.RESIZE_MODE_ZOOM, "Stretch" to AspectRatioFrameLayout.RESIZE_MODE_FILL)

private fun Player.playing(): Playing {
    fun format(type: Int) = currentTracks.groups.firstOrNull { it.type == type && it.isSelected }?.let { group ->
        (0 until group.length).firstOrNull(group::isTrackSelected)?.let(group::getTrackFormat)
    }
    val video = format(C.TRACK_TYPE_VIDEO)
    val audio = format(C.TRACK_TYPE_AUDIO)
    val size = videoSize
    val range = when {
        video?.sampleMimeType == MimeTypes.VIDEO_DOLBY_VISION -> ""
        else -> when (video?.colorInfo?.colorTransfer) {
            C.COLOR_TRANSFER_ST2084 -> "HDR"
            C.COLOR_TRANSFER_HLG -> "HLG"
            C.COLOR_TRANSFER_SDR -> "SDR"
            else -> ""
        }
    }
    return Playing(
        width = size.width.takeIf { it > 0 } ?: video?.width?.coerceAtLeast(0) ?: 0,
        height = size.height.takeIf { it > 0 } ?: video?.height?.coerceAtLeast(0) ?: 0,
        video = video?.sampleMimeType, range = range, bitrate = video?.bitrate?.coerceAtLeast(0) ?: 0,
        audio = audio?.sampleMimeType, channels = audio?.channelCount?.coerceAtLeast(0) ?: 0,
    )
}

@Composable
internal fun Controls(player: Player, title: Title, stream: Stream?, options: Options,
                      initiallyPaused: Boolean, prefs: PlayerPreferences, client: Jellyfin?, metadata: JSONObject?,
                      queue: EpisodeQueue, log: PlaybackLog, nextEpisode: (() -> Unit)?, onVisible: (Boolean) -> Unit, close: () -> Unit, change: (Options) -> Unit) {
    val focus = remember { FocusRequester() }
    var row by remember { mutableStateOf(PlayerRow.TRANSPORT) }
    var column by remember { mutableIntStateOf(0) }
    val chips = remember(stream, options) { languageChips(stream, options) }
    var chipIndex by remember(chips) { mutableIntStateOf(chips.indexOfFirst { it.active }.coerceAtLeast(0)) }
    val heading = remember(title, metadata) { playerHeading(title, metadata) }
    var panel by remember { mutableStateOf<Panel?>(null) }
    var selection by remember { mutableIntStateOf(0) }
    var showing by remember { mutableStateOf(false) }
    var activity by remember { mutableIntStateOf(0) }
    var paused by remember { mutableStateOf(initiallyPaused) }
    var position by remember { mutableLongStateOf(0L) }
    var duration by remember { mutableLongStateOf(0L) }
    var now by remember { mutableLongStateOf(System.currentTimeMillis()) }
    // A time being previewed on the timeline. Nothing seeks until OK.
    var target by remember { mutableStateOf<Long?>(null) }
    var facts by remember { mutableStateOf(emptyList<Pair<String, String>>()) }
    val sound = LocalPreviewSound.current
    val context = LocalContext.current
    val hours24 = remember(context) { android.text.format.DateFormat.is24HourFormat(context) }
    val tiles = rememberTiles(client, metadata.takeIf { stream != null }, stream?.itemId, stream?.sourceId)
    val top = remember(title.kind, nextEpisode != null, sound.muted) {
        buildList {
            add(PlayerAction.BACK)
            if (title.kind == "Trailer") add(if (sound.muted) PlayerAction.UNMUTE else PlayerAction.MUTE)
            else add(PlayerAction.OPTIONS)
            if (nextEpisode != null) add(PlayerAction.NEXT)
        }
    }
    val nextFocused = showing && panel == null && row == PlayerRow.HEADER && top.getOrNull(column) == PlayerAction.NEXT
    DisposableEffect(nextFocused) {
        queue.nextFocused = nextFocused
        onDispose { queue.nextFocused = false }
    }
    LaunchedEffect(Unit) { focus.requestFocus() }
    LaunchedEffect(activity, paused, panel) {
        if (!paused && panel == null) {
            delay(4500)
            showing = false
            row = PlayerRow.TRANSPORT
            column = 0
            target = null
        }
    }
    LaunchedEffect(showing, paused) {
        onVisible(showing || paused)
        while (showing || paused) {
            position = player.currentPosition
            duration = player.duration.coerceAtLeast(0)
            now = System.currentTimeMillis()
            delay(300)
        }
    }
    DisposableEffect(player) {
        val listener = object : Player.Listener {
            override fun onPlayWhenReadyChanged(playWhenReady: Boolean, reason: Int) {
                paused = !playWhenReady
                if (paused) showing = true
            }
        }
        player.addListener(listener)
        onDispose { player.removeListener(listener) }
    }
    fun toggle() { if (player.playWhenReady) player.pause() else player.play() }
    fun pick(next: Options) {
        panel = null
        if (next != options) change(next)
    }
    fun rowsOf(of: Panel): List<Entry> = when (of) {
        Panel.QUALITY -> qualityChoices(stream?.sourceHeight ?: 0, options.quality).map { mode ->
            Entry(mode.label, mode.detail, checked = mode == options.quality) {
                if (mode == options.quality) panel = null else pick(options.copy(quality = mode, fallback = false, convertAudio = false))
            }
        }
        Panel.TRACKS -> listOf(
            Entry("Audio", stream?.audio?.find { it.index == stream.audioIndex }?.shortName() ?: "Default", opens = Panel.AUDIO),
            Entry("Subtitles", options.sub?.shortName() ?: "Off", opens = Panel.SUBTITLES))
        Panel.AUDIO -> stream?.audio.orEmpty().map {
            val current = it.index == stream?.audioIndex
            Entry(it.label, checked = current) { if (current) panel = null else pick(options.copy(audio = it.index)) }
        }.ifEmpty { listOf(Entry("No audio tracks") { panel = null }) }
        Panel.SUBTITLES -> listOf(Entry("Off", checked = options.sub == null) { pick(options.copy(sub = null)) }) +
            stream?.subtitles.orEmpty().map { Entry(it.label, checked = options.sub == it) { pick(options.copy(sub = it)) } }
        Panel.SETTINGS -> listOfNotNull(
            if (stream != null) Entry("Quality", options.quality.label, opens = Panel.QUALITY) else null,
            Entry(Panel.SPEED.title, speedLabel(prefs.speed), opens = Panel.SPEED),
            Entry(Panel.ASPECT.title, Aspects.firstOrNull { it.second == prefs.resizeMode }?.first.orEmpty(), opens = Panel.ASPECT),
            // Only a text track is drawn by the player. A burned-in one is part of the picture.
            if (stream?.captionUrl != null) Entry(Panel.TIMING.title, offsetLabel(prefs.offsetMs), opens = Panel.TIMING) else null,
            if (nextEpisode != null || title.kind == "Episode")
                Entry("Autoplay next episode", if (prefs.autoplay) "On" else "Off") { prefs.autoplay = !prefs.autoplay } else null,
            Entry(Panel.INFO.title, opens = Panel.INFO))
        Panel.SPEED -> Speeds.map { Entry(speedLabel(it), checked = it == prefs.speed) { prefs.speed = it } }
        Panel.ASPECT -> Aspects.map { (label, mode) -> Entry(label, checked = mode == prefs.resizeMode) { prefs.resizeMode = mode } }
        Panel.TIMING -> listOf(
            Entry("Later", "+0.1 s") { prefs.offsetMs = shiftOffset(prefs.offsetMs, 1) },
            Entry("Earlier", "−0.1 s") { prefs.offsetMs = shiftOffset(prefs.offsetMs, -1) },
            Entry("Reset") { prefs.offsetMs = 0 })
        Panel.INFO -> facts.map { Entry(it.first, it.second) }
    }
    fun open(next: Panel) {
        if (next == Panel.INFO) {
            facts = playbackInfo(metadata.takeIf { stream != null }, stream?.sourceId, stream?.transcode, stream?.audioIndex, player.playing()) + log.rows()
        }
        panel = next
        selection = rowsOf(next).indexOfFirst { it.checked }.coerceAtLeast(0)
    }
    fun leave() {
        val from = panel
        panel = from?.parent
        from?.parent?.let { parent ->
            selection = rowsOf(parent).indexOfFirst { it.opens == from }.coerceAtLeast(0)
        }
    }
    fun activate() {
        val current = panel ?: return
        val entry = rowsOf(current).getOrNull(selection)
        entry?.act?.invoke()
        when {
            entry?.opens != null -> open(entry.opens)
            current == Panel.SPEED || current == Panel.ASPECT || current == Panel.INFO -> leave()
        }
    }
    fun back() {
        activity++
        when {
            target != null -> target = null
            panel != null -> leave()
            else -> close()
        }
    }
    BackHandler { back() }
    fun topAction(i: Int) {
        column = i
        row = PlayerRow.HEADER
        when (top[i]) {
            PlayerAction.BACK -> close()
            PlayerAction.OPTIONS -> open(Panel.SETTINGS)
            PlayerAction.NEXT -> nextEpisode?.invoke()
            PlayerAction.MUTE, PlayerAction.UNMUTE -> sound.toggle()
        }
    }
    fun chooseChip(i: Int) {
        chipIndex = i
        row = PlayerRow.LANGUAGES
        val choice = chips[i].choice
        if (choice != null) pick(choice) else open(Panel.TRACKS)
    }
    fun seekable() = player.isCurrentMediaItemSeekable && player.duration > 0
    // ExoPlayer reports the new position as soon as it is asked to seek, so the bar never jumps back.
    fun commit(ms: Long) {
        target = null
        position = ms
        player.seekTo(ms)
    }
    fun seek(delta: Int) {
        if (seekable()) commit((player.currentPosition + delta * 10_000L).coerceIn(0, player.duration))
    }
    fun scrub(delta: Int, repeat: Int) {
        if (seekable()) target = ((target ?: player.currentPosition) + delta * scrubStep(repeat)).coerceIn(0, player.duration)
    }
    Box(Modifier.fillMaxSize().focusRequester(focus).onPreviewKeyEvent {
        val key = it.nativeKeyEvent
        if (key.keyCode == KeyEvent.KEYCODE_BACK) {
            if (key.action == KeyEvent.ACTION_UP && !key.isCanceled) back()
            return@onPreviewKeyEvent true
        }
        if (key.handleSelect {
            activity++
            showing = true
            val preview = target
            when {
                panel != null -> activate()
                row == PlayerRow.HEADER -> topAction(column)
                row == PlayerRow.LANGUAGES -> chooseChip(chipIndex)
                preview != null -> commit(preview)
                else -> toggle()
            }
        }) return@onPreviewKeyEvent true
        if (key.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        val open = panel
        when (key.keyCode) {
            KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE -> toggle()
            KeyEvent.KEYCODE_MEDIA_PLAY -> player.play()
            KeyEvent.KEYCODE_MEDIA_PAUSE -> player.pause()
            KeyEvent.KEYCODE_MEDIA_REWIND -> seek(-1)
            KeyEvent.KEYCODE_MEDIA_FAST_FORWARD -> seek(1)
            KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN -> {
                val dy = if (key.keyCode == KeyEvent.KEYCODE_DPAD_UP) -1 else 1
                if (open != null) {
                    selection = (selection + dy).coerceIn(rowsOf(open).indices)
                } else {
                    target = null
                    row = row.move(down = dy > 0, hasLanguages = chips.isNotEmpty())
                }
            }
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_DPAD_RIGHT -> {
                val dx = if (key.keyCode == KeyEvent.KEYCODE_DPAD_LEFT) -1 else 1
                when {
                    open == Panel.TIMING -> prefs.offsetMs = shiftOffset(prefs.offsetMs, dx)
                    // The press that reveals hidden controls does nothing else.
                    open != null || (!showing && !paused) -> Unit
                    row == PlayerRow.HEADER -> column = (column + dx).coerceIn(top.indices)
                    row == PlayerRow.TRANSPORT -> scrub(dx, key.repeatCount)
                    else -> chipIndex = (chipIndex + dx).coerceIn(chips.indices)
                }
            }
            else -> return@onPreviewKeyEvent false
        }
        activity++
        showing = true
        true
    }.focusable()) {
        if (!showing && !paused) return@Box
        Box(Modifier.fillMaxSize().background(Brush.verticalGradient(0f to Color.Black.copy(.82f),
            .31f to Color.Transparent, .56f to Color.Transparent, 1f to Color.Black.copy(.92f))))
        if (panel == null) {
            PlayerHeader(heading, top, column.takeIf { row == PlayerRow.HEADER }, ::topAction)
            Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth(), contentAlignment = Alignment.BottomCenter) {
                PlayerBar(paused, position, duration, target, tiles, chips, row, chipIndex, ::toggle, ::chooseChip)
            }
        }
        panel?.let { open ->
            val rows = rowsOf(open)
            val list = rememberLazyListState()
            LaunchedEffect(open, selection) { list.scrollToItem((if (open == Panel.INFO) selection else selection - 2).coerceAtLeast(0)) }
            Column(Modifier.align(Alignment.CenterEnd).padding(end = Gutter).width(if (open == Panel.INFO) 500.dp else 410.dp)
                .background(Ink, RoundedCornerShape(14.dp)).padding(22.dp)) {
                Heading(open.title)
                if (open == Panel.SETTINGS && duration > 0) {
                    Text("Ends at " + endsAt(now, duration - position, prefs.speed, ZoneId.systemDefault(), hours24),
                        color = Muted, fontSize = 14.sp)
                }
                if (open == Panel.TIMING) {
                    Text("${offsetLabel(prefs.offsetMs)}  •  Left and Right adjust", color = Muted, fontSize = 14.sp)
                }
                Spacer(Modifier.height(12.dp))
                LazyColumn(state = list, modifier = Modifier.heightIn(max = 290.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    itemsIndexed(rows) { i, entry -> MenuRow(entry, open != Panel.INFO && i == selection, open == Panel.INFO) }
                }
            }
        }
    }
}

// Not clickable: the overlay is the only focus target, so the D-pad can never land on a row by itself.
@Composable
private fun MenuRow(entry: Entry, focused: Boolean, plain: Boolean) {
    Row(Modifier.fillMaxWidth().background(when { focused -> Color.White; plain -> Color.Transparent; else -> ActionFill },
        RoundedCornerShape(22.dp)).semantics { selected = focused }.padding(horizontal = 16.dp, vertical = if (plain) 4.dp else 10.dp),
        horizontalArrangement = Arrangement.spacedBy(14.dp)) {
        Text((if (entry.checked) "✓  " else "") + entry.label, color = if (focused) Ink else if (plain) Muted else Color.White,
            fontFamily = Inter, fontSize = 15.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
            modifier = if (plain) Modifier.width(96.dp) else Modifier.weight(1f))
        if (entry.value.isNotEmpty()) {
            Text(entry.value, color = if (focused) Ink else if (plain) Color.White else Muted, fontFamily = Inter, fontSize = 15.sp,
                maxLines = if (plain) 2 else 1, overflow = TextOverflow.Ellipsis,
                modifier = Modifier.widthIn(max = if (plain) 322.dp else 190.dp))
        }
    }
}

@Composable
internal fun Control(label: String, focused: Boolean, click: () -> Unit) {
    Text(label, color = if (focused) Ink else Color.White, fontFamily = Inter, fontSize = 15.sp,
        maxLines = 1, overflow = TextOverflow.Ellipsis,
        modifier = Modifier.background(if (focused) Color.White else ActionFill, RoundedCornerShape(22.dp))
            .semantics { selected = focused }.clickable(onClick = click).padding(horizontal = 16.dp, vertical = 10.dp))
}
