package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException

/**
 * What the user watched lately, newest first, one row per day. Coming back to it reloads what was already listed, so a
 * title marked unwatched meanwhile drops off; the cursor stays on the same card when it is still there.
 */
@Composable
internal fun WatchHistory(client: Jellyfin, active: Boolean, open: (Title) -> Unit, back: () -> Unit) {
    var played by remember { mutableStateOf<List<Played>?>(null) }
    var fetched by remember { mutableIntStateOf(0) }
    var more by remember { mutableStateOf(false) }
    var loading by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf(false) }
    var reload by remember { mutableIntStateOf(0) }
    var nextPage by remember { mutableIntStateOf(0) }
    var row by remember { mutableIntStateOf(0) }
    var selectedKey by remember { mutableStateOf<String?>(null) }
    val list = rememberLazyListState()
    val focus = remember { FocusRequester() }
    val days = remember(played) { historyDays(played.orEmpty()) }
    var refreshFailed by remember { mutableStateOf(false) }
    suspend fun load(start: Int, limit: Int) {
        loading = true
        error = false
        try {
            if (start == 0) client.awaitStops()
            val page = client.history(start, limit)
            played = if (start == 0) page.played else played.orEmpty() + page.played
            fetched = start + page.played.size
            more = page.more
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (_: Exception) {
            refreshFailed = start == 0
            error = true
        }
        loading = false
    }
    var wasActive by remember { mutableStateOf(active) }
    LaunchedEffect(active) {
        if (active && !wasActive && played != null) reload++
        wasActive = active
    }
    LaunchedEffect(reload) { load(0, if (played == null) HistoryLimit else fetched.coerceIn(HistoryLimit, 200)) }
    LaunchedEffect(nextPage) { if (nextPage > 0) load(fetched, HistoryLimit) }
    val safeRow = row.coerceIn(0, (days.size - 1).coerceAtLeast(0))
    val day = days.getOrNull(safeRow)
    val position = day?.entries?.indexOfFirst { it.key == selectedKey }?.takeIf { it >= 0 } ?: 0
    LaunchedEffect(safeRow, fetched, loading) {
        if (safeRow >= days.size - 2 && more && !loading && !error) nextPage++
    }
    if (!active) return
    LaunchedEffect(Unit) { focus.requestFocus() }
    LaunchedEffect(safeRow) { if (days.isNotEmpty()) list.animateScrollToItem(safeRow) }
    fun pick(dayIndex: Int, entry: Int) {
        row = dayIndex
        selectedKey = days.getOrNull(dayIndex)?.entries?.getOrNull(entry)?.key
    }
    BackHandler(onBack = back)
    Column(Modifier.fillMaxSize().background(Ink).focusRequester(focus).onPreviewKeyEvent {
        val event = it.nativeKeyEvent
        if (event.keyCode == KeyEvent.KEYCODE_BACK) {
            if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) back()
            return@onPreviewKeyEvent true
        }
        if (event.handleSelect {
            if (error && days.isEmpty()) reload++
            else day?.entries?.getOrNull(position)?.let { open(it.target) }
        }) return@onPreviewKeyEvent true
        if (event.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_UP -> if (safeRow > 0) pick(safeRow - 1, 0)
            KeyEvent.KEYCODE_DPAD_DOWN -> if (safeRow < days.lastIndex) pick(safeRow + 1, 0)
                else if (error && !loading) { if (refreshFailed) reload++ else nextPage++ }
            KeyEvent.KEYCODE_DPAD_LEFT -> if (position > 0) pick(safeRow, position - 1)
            KeyEvent.KEYCODE_DPAD_RIGHT -> if (day != null && position < day.entries.lastIndex) pick(safeRow, position + 1)
            else -> return@onPreviewKeyEvent false
        }
        true
    }.focusable().padding(top = 28.dp)) {
        Box(Modifier.padding(start = Gutter, bottom = 14.dp)) { Heading("History") }
        when {
            days.isEmpty() && error -> Text("Couldn’t load your history. Press OK to retry.",
                Modifier.padding(start = Gutter), color = Color.White)
            error -> Text("Couldn’t load history. Press Down on the last row to retry.",
                Modifier.padding(start = Gutter), color = Muted)
            played == null -> Text("Loading…", Modifier.padding(start = Gutter), color = Muted)
            days.isEmpty() -> Column(Modifier.padding(start = Gutter), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("Nothing watched yet", color = Color.White, fontSize = 18.sp)
                Text("Movies and episodes you play show up here, newest first.", color = Muted)
            }
        }
        LazyColumn(state = list, userScrollEnabled = false, contentPadding = PaddingValues(bottom = 180.dp)) {
            itemsIndexed(days, key = { _, entry -> entry.label }) { i, entry ->
                val cursor = if (i == safeRow) position else 0
                DetailStrip(entry.label, entry.entries.size, cursor) { j ->
                    Card(entry.entries[j].card, client, poster = false, focused = i == safeRow && j == position) {
                        pick(i, j)
                        open(entry.entries[j].target)
                    }
                }
            }
        }
    }
}
