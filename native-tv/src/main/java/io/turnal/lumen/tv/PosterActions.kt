package io.turnal.lumen.tv

import android.view.KeyEvent
import android.view.ViewConfiguration
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import androidx.tv.material3.Text
import kotlinx.coroutines.delay

internal class PosterSelection {
    var focused: Title? = null
    var menu by mutableStateOf<Title?>(null)

    private var held = false
    fun intercept(key: KeyEvent): Boolean {
        val item = focused ?: return false
        if (key.keyCode != KeyEvent.KEYCODE_DPAD_CENTER && key.keyCode != KeyEvent.KEYCODE_ENTER) return false
        // Some remotes send a long-press repeat but use the initial event time for key-up.
        if (key.action == KeyEvent.ACTION_DOWN) {
            held = key.isLongPress || key.repeatCount > 0
            return false
        }
        if (key.action != KeyEvent.ACTION_UP || key.isCanceled ||
            (!held && key.eventTime - key.downTime < ViewConfiguration.getLongPressTimeout())) return false
        held = false
        menu = item
        return true
    }
}

internal val LocalPoster = staticCompositionLocalOf<PosterSelection?> { null }
internal val LocalBadges = compositionLocalOf<Map<String, MyRequest>> { emptyMap() }

@Composable
internal fun PosterMenu(title: Title, client: Jellyfin?, close: () -> Unit, play: () -> Unit, open: () -> Unit) {
    val page = remember(title) { DetailPage(title) }
    var edit by remember { mutableStateOf<DetailAction?>(null) }
    LaunchedEffect(title) {
        if (client != null && title.playable) page.info = optionalSection {
            client.request("Items/${title.id}").titleInfo(title)
        }
    }
    if (edit != null && client != null) {
        EditDialog(edit!!, page, client, close)
        return
    }
    Dialog(onDismissRequest = close) {
        Column(Modifier.width(390.dp).background(Ink, RoundedCornerShape(18.dp)).padding(24.dp),
            verticalArrangement = Arrangement.spacedBy(13.dp)) {
            Text(title.name, fontSize = 21.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
            val playable = title.playable || client == null
            if (playable) Action(if ((client?.resumePosition(title) ?: 0) > 0) "Resume" else "Play",
                first = true, icon = R.drawable.ic_play, click = play)
            Action("More info", first = !playable, icon = R.drawable.ic_info, click = open)
            page.info?.title?.let { current ->
                listOf(DetailAction.FAVORITE, DetailAction.WATCHED).forEach { action ->
                    Action(action.caption(current, false, null), icon = action.icon) { edit = action }
                }
            }
            Action("Back", icon = R.drawable.ic_chevron_left, click = close)
        }
    }
}

internal fun List<MyRequest>.badges() = buildMap {
    for (request in this@badges) {
        request.title.catalogPath?.let { put(it, request) }
        request.title.id?.let { put(it, request) }
    }
}

@Composable
internal fun requestBadges(client: Jellyfin?, active: Boolean): Map<String, MyRequest> {
    var badges by remember(client) { mutableStateOf(emptyMap<String, MyRequest>()) }
    val state by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    LaunchedEffect(active, state, client) {
        if (client == null || !active || state != Lifecycle.State.RESUMED ||
            optionalSection { client.requestsEnabled() } != true) return@LaunchedEffect
        while (true) {
            val mine = optionalSection { client.mine() } ?: break
            badges = mine.badges()
            delay(refreshDelay(mine) ?: break)
        }
    }
    return badges
}

@Composable
internal fun PosterBadge(item: Title) {
    val badges = LocalBadges.current
    val request = badges[item.catalogPath] ?: badges[item.id] ?: return
    if (request.filter == RequestFilter.READY && item.playable) return
    Column(Modifier.padding(7.dp).background(Ink.copy(.9f), RoundedCornerShape(6.dp)).padding(6.dp)) {
        val percent = request.percent?.takeIf { request.filter == RequestFilter.DOWNLOADING }
        Text(request.label + if (percent != null) "  $percent%" else "", fontSize = 11.sp,
            color = Color.White, maxLines = 1)
        request.seconds?.let { Text(timeLeft(it), color = Color.White, fontSize = 10.sp) }
        if (percent != null) Box(Modifier.padding(top = 3.dp).width(86.dp).height(2.dp).background(ActionFill)) {
            Box(Modifier.fillMaxHeight().fillMaxWidth(percent / 100f).background(Accent))
        }
    }
}
