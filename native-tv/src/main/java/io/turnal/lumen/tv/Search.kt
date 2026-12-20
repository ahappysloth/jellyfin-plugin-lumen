package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay

/** Library search by kind, then people, then titles to request: one row each, like the desktop client's sections. */
@Composable
internal fun Search(client: Jellyfin?, visible: Boolean, inMenu: Boolean, toMenu: () -> Unit, open: (Title) -> Unit) {
    val field = remember { FocusRequester() }
    val focus = remember { FocusRequester() }
    val list = rememberLazyListState()
    var query by remember { mutableStateOf("") }
    var inField by remember { mutableStateOf(true) }
    var results by remember(query) { mutableStateOf<List<SearchSection>?>(null) }
    var loading by remember { mutableStateOf(false) }
    var error by remember(query) { mutableStateOf(false) }
    var retry by remember { mutableIntStateOf(0) }
    var row by remember { mutableIntStateOf(0) }
    val positions = remember { mutableStateMapOf<Int, Int>() }
    val sections = results.orEmpty()
    LaunchedEffect(query, retry) {
        error = false
        if (query.isBlank()) {
            results = null
            loading = false
            return@LaunchedEffect
        }
        loading = true
        delay(250)
        try {
            results = client?.search(query) ?: sampleSearch(query)
            row = 0
            positions.clear()
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (_: Exception) {
            error = true
        }
        loading = false
    }
    if (!visible) return
    LaunchedEffect(inMenu, inField) {
        if (!inMenu) (if (inField) field else focus).requestFocus()
    }
    LaunchedEffect(row, inField) { if (!inField && sections.isNotEmpty()) list.animateScrollToItem(row) }
    fun select() {
        if (error) retry++
        else sections.getOrNull(row)?.let { section -> section.titles.getOrNull(positions[row] ?: 0)?.let(open) }
    }
    Column(Modifier.fillMaxSize().padding(top = HeaderHeight).focusRequester(focus).onPreviewKeyEvent {
        val event = it.nativeKeyEvent
        if (inMenu) return@onPreviewKeyEvent false
        if (!inField && event.handleSelect { select() }) return@onPreviewKeyEvent true
        if (event.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        if (inField) {
            when (event.keyCode) {
                KeyEvent.KEYCODE_DPAD_UP -> toMenu()
                KeyEvent.KEYCODE_DPAD_DOWN -> if (sections.isNotEmpty() || error) inField = false
                else -> return@onPreviewKeyEvent false
            }
            return@onPreviewKeyEvent true
        }
        val count = sections.getOrNull(row)?.titles?.size ?: 0
        val position = positions[row] ?: 0
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_UP -> if (row > 0) row-- else inField = true
            KeyEvent.KEYCODE_DPAD_DOWN -> row = (row + 1).coerceAtMost((sections.size - 1).coerceAtLeast(0))
            KeyEvent.KEYCODE_DPAD_LEFT -> if (position > 0) positions[row] = position - 1 else toMenu()
            KeyEvent.KEYCODE_DPAD_RIGHT -> if (position < count - 1) positions[row] = position + 1
            else -> return@onPreviewKeyEvent false
        }
        true
    }.focusable()) {
        val shape = RoundedCornerShape(10.dp)
        BasicTextField(value = query, onValueChange = { query = it }, singleLine = true,
            modifier = Modifier.padding(horizontal = Gutter, vertical = 10.dp).focusRequester(field).fillMaxWidth()
                .onFocusChanged { if (it.isFocused) inField = true }
                .background(Color.White.copy(.08f), shape)
                .border(2.dp, if (inField && !inMenu) Accent else Color.Transparent, shape).padding(14.dp),
            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
            keyboardActions = KeyboardActions(onSearch = { if (sections.isNotEmpty()) inField = false }),
            textStyle = TextStyle(fontFamily = Inter, color = Color.White, fontSize = 16.sp),
            cursorBrush = SolidColor(Accent), decorationBox = { edit ->
                if (query.isEmpty()) Text("Search movies, shows, episodes and people", color = Muted)
                edit()
            })
        val message = when {
            error -> "Couldn’t search. Press OK to retry."
            query.isBlank() -> null
            results == null || (loading && sections.isEmpty()) -> "Searching…"
            sections.isEmpty() -> "No results for “${query.trim()}”"
            else -> null
        }
        if (message != null) Text(message, Modifier.padding(start = Gutter, top = 8.dp),
            color = if (error) Color.White else Muted)
        LazyColumn(state = list, userScrollEnabled = false, contentPadding = PaddingValues(top = 8.dp, bottom = 180.dp)) {
            itemsIndexed(sections, key = { _, section -> section.name }) { i, section ->
                val active = !inMenu && !inField && i == row
                val cursor = positions[i] ?: 0
                DetailStrip(section.name, section.titles.size, cursor) { j ->
                    val title = section.titles[j]
                    val focused = active && j == cursor
                    if (section.style == SearchStyle.PERSON)
                        Box(Modifier.clickable { row = i; positions[i] = j; inField = false; open(title) }) {
                            CastCard(Person(title.name, "", title.poster, title.id), client, focused)
                        }
                    else Card(title, client, section.style == SearchStyle.POSTER, focused) {
                        row = i
                        positions[i] = j
                        inField = false
                        open(title)
                    }
                }
            }
        }
    }
}
