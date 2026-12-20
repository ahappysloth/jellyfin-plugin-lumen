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
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import kotlinx.coroutines.launch

// A biography longer than this gets a Read more button, as on the desktop client.
private const val LongBio = 420

internal fun titleCount(count: Int) = if (count == 1) "1 title" else "$count titles"

private data class PageButton(val label: String, val icon: Int)

@Composable
private fun loadRelated(page: DetailPage, client: Jellyfin?, load: suspend Jellyfin.(String) -> List<Title>): (() -> Unit)? {
    var attempt by remember { mutableIntStateOf(0) }
    var failed by remember { mutableStateOf(false) }
    LaunchedEffect(attempt) {
        val id = page.original.id
        if (page.related == null) page.related = if (client == null || id == null) emptyList()
            else optionalSection { client.load(id) }
        failed = page.related == null
    }
    return if (failed) ({ failed = false; attempt++ }) else null
}

/** An actor or crew member: portrait, life dates, biography, then the library titles they're in, newest first. */
@Composable
internal fun PersonDetails(page: DetailPage, client: Jellyfin?, back: () -> Unit, open: (Title) -> Unit) {
    val info = page.info ?: TitleInfo(page.original)
    val person = info.title
    val bio = person.overview.trim()
    val long = bio.length > LongBio
    val scroll = rememberScrollState()
    LaunchedEffect(Unit) {
        if (page.info == null && client != null) page.info = optionalSection { client.info(page.original) } ?: TitleInfo(page.original)
    }
    val failed = loadRelated(page, client) { id -> personTitles(id) }
    val buttons = buildList {
        add(PageButton("Back", R.drawable.ic_chevron_left))
        if (long) add(PageButton(if (page.expanded) "Show less" else "Read more", R.drawable.ic_info))
    }
    GridPage(page, client, back, open, failed, "Known for", "Nothing with this person in your library.", buttons,
        press = { if (it == 0) back() else page.expanded = !page.expanded }, bio = scroll.takeIf { page.expanded }) { focused ->
        Row(Modifier.fillMaxWidth().padding(start = Gutter, end = Gutter, top = 24.dp, bottom = 26.dp),
            horizontalArrangement = Arrangement.spacedBy(32.dp)) {
            Portrait(person, client)
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                PageButtons(buttons, focused) { if (it == 0) back() else page.expanded = !page.expanded }
                Text(person.name, color = Color.White, fontSize = 38.sp, fontWeight = FontWeight.SemiBold,
                    letterSpacing = (-.8).sp, lineHeight = 42.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
                personFacts(info).forEach { Text(it, color = Muted, fontSize = 15.sp) }
                if (bio.isNotEmpty()) {
                    if (page.expanded) Box(Modifier.heightIn(max = 230.dp).verticalScroll(scroll)) {
                        Text(bio, color = Color.White, fontSize = 15.sp, lineHeight = 22.sp)
                    } else Text(bio, color = Color.White, fontSize = 15.sp, lineHeight = 22.sp,
                        maxLines = 6, overflow = TextOverflow.Ellipsis)
                }
            }
        }
    }
}

/** A collection (box set): its artwork and overview over its titles, oldest first. */
@Composable
internal fun CollectionDetails(page: DetailPage, client: Jellyfin?, back: () -> Unit, open: (Title) -> Unit) {
    val info = page.info ?: TitleInfo(page.original)
    val title = info.title
    val genre = page.original.kind == "Genre"
    val items = page.related.orEmpty()
    LaunchedEffect(Unit) {
        if (!genre && page.info == null && client != null) page.info = optionalSection { client.info(page.original) } ?: TitleInfo(page.original)
    }
    val failed = loadRelated(page, client) { id -> collectionTitles(id, genre) }
    val buttons = listOf(PageButton("Back", R.drawable.ic_chevron_left))
    GridPage(page, client, back, open, failed, if (genre) "In this genre" else "In this collection", "No titles found.", buttons,
        press = { back() }, bio = null) { focused ->
        Box(Modifier.fillMaxWidth().height(360.dp)) {
            Artwork(client, if (title.backdrop != null) title else title.copy(backdrop = items.firstOrNull()?.backdrop), large = true)
            Scrim()
            Box(Modifier.padding(start = Gutter, top = 24.dp)) { PageButtons(buttons, focused) { back() } }
            Column(Modifier.align(Alignment.BottomStart).padding(start = Gutter, end = Gutter, bottom = 28.dp).widthIn(max = 560.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp)) {
                TitleHeading(title, client)
                if (items.isNotEmpty()) Text(titleCount(items.size), color = Color.White, fontSize = 15.sp, fontWeight = FontWeight.Medium)
                if (title.overview.isNotBlank()) Text(title.overview, color = Color.White, fontSize = 15.sp, lineHeight = 21.sp,
                    maxLines = 3, overflow = TextOverflow.Ellipsis)
            }
        }
    }
}

@Composable
private fun Portrait(person: Title, client: Jellyfin?) {
    val loader = LocalArtwork.current
    Box(Modifier.size(180.dp, 270.dp).clip(RoundedCornerShape(12.dp)).background(Color(0xff262629)),
        contentAlignment = Alignment.Center) {
        Text(person.name.split(' ').take(2).joinToString("") { it.take(1).uppercase() },
            color = Muted, fontWeight = FontWeight.SemiBold, fontSize = 44.sp)
        if (person.poster != null && client != null && loader != null) {
            AsyncImage(model = client.art(person.poster, 440), imageLoader = loader, contentDescription = null,
                contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
        }
    }
}

@Composable
private fun PageButtons(buttons: List<PageButton>, focused: Int?, press: (Int) -> Unit) {
    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
        buttons.forEachIndexed { i, button -> DetailButton(button.label, focused == i, button.icon) { press(i) } }
    }
}

/**
 * A header with buttons over a poster grid. The cursor lives in the page, so backing out of a title returns to it:
 * the header's button in positions[HEADER], the grid's card in positions[RELATED].
 */
@Composable
private fun GridPage(page: DetailPage, client: Jellyfin?, back: () -> Unit, open: (Title) -> Unit, retry: (() -> Unit)?,
                     label: String, empty: String, buttons: List<PageButton>, press: (Int) -> Unit,
                     bio: ScrollState?, header: @Composable (Int?) -> Unit) {
    val items = page.related
    val focus = remember { FocusRequester() }
    val list = rememberLazyListState()
    val scope = rememberCoroutineScope()
    val inGrid = page.row == SectionRow.RELATED && !items.isNullOrEmpty()
    val cursor = (page.positions[SectionRow.RELATED] ?: 0).coerceIn(0, (items.orEmpty().size - 1).coerceAtLeast(0))
    val button = (page.positions[SectionRow.HEADER] ?: 0).coerceIn(buttons.indices)
    LaunchedEffect(Unit) { focus.requestFocus() }
    LaunchedEffect(inGrid, cursor / Columns) {
        if (inGrid) list.animateScrollToItem(1 + cursor / Columns) else list.animateScrollToItem(0)
    }
    fun scrollBio(dy: Int): Boolean {
        val text = bio ?: return false
        if (if (dy > 0) !text.canScrollForward else !text.canScrollBackward) return false
        scope.launch { text.animateScrollTo((text.value + dy * text.viewportSize * 3 / 4).coerceIn(0, text.maxValue)) }
        return true
    }
    fun moveGrid(next: Int) { page.positions[SectionRow.RELATED] = next }
    BackHandler(onBack = back)
    Box(Modifier.fillMaxSize().background(Ink).focusRequester(focus).onPreviewKeyEvent {
        val event = it.nativeKeyEvent
        if (event.keyCode == KeyEvent.KEYCODE_BACK) {
            if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) back()
            return@onPreviewKeyEvent true
        }
        if (event.handleSelect { if (inGrid) items?.getOrNull(cursor)?.let(open) else press(button) })
            return@onPreviewKeyEvent true
        if (event.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        val size = items.orEmpty().size
        if (!inGrid) when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_LEFT -> page.positions[SectionRow.HEADER] = (button - 1).coerceAtLeast(0)
            KeyEvent.KEYCODE_DPAD_RIGHT -> page.positions[SectionRow.HEADER] = (button + 1).coerceAtMost(buttons.lastIndex)
            KeyEvent.KEYCODE_DPAD_UP -> scrollBio(-1)
            KeyEvent.KEYCODE_DPAD_DOWN -> if (!scrollBio(1)) {
                if (retry != null) retry() else if (size > 0) {
                    page.row = SectionRow.RELATED
                    moveGrid(cursor)
                }
            }
            else -> return@onPreviewKeyEvent false
        } else when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_LEFT -> if (cursor % Columns > 0) moveGrid(cursor - 1)
            KeyEvent.KEYCODE_DPAD_RIGHT -> if (cursor % Columns != Columns - 1 && cursor < size - 1) moveGrid(cursor + 1)
            KeyEvent.KEYCODE_DPAD_UP -> if (cursor >= Columns) moveGrid(cursor - Columns) else page.row = SectionRow.HEADER
            KeyEvent.KEYCODE_DPAD_DOWN -> if ((cursor / Columns + 1) * Columns < size) moveGrid((cursor + Columns).coerceAtMost(size - 1))
            else -> return@onPreviewKeyEvent false
        }
        true
    }.focusable()) {
        LazyColumn(state = list, userScrollEnabled = false, modifier = Modifier.fillMaxSize(),
            contentPadding = PaddingValues(bottom = 48.dp)) {
            item { header(if (inGrid) null else button) }
            item {
                Row(Modifier.padding(start = Gutter, end = Gutter), verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    SectionTitle(label)
                    if (!items.isNullOrEmpty()) Text(items.size.toString(), color = Muted, fontSize = 15.sp,
                        modifier = Modifier.padding(bottom = 10.dp))
                }
                when {
                    retry != null -> Text("Couldn’t load titles. Press Down to retry.", Modifier.padding(start = Gutter), color = Muted)
                    items == null -> Text("Loading…", Modifier.padding(start = Gutter), color = Muted)
                    items.isEmpty() -> Text(empty, Modifier.padding(start = Gutter), color = Muted)
                }
            }
            itemsIndexed(items.orEmpty().chunked(Columns)) { r, row ->
                Row(Modifier.fillMaxWidth().padding(horizontal = Gutter - 4.dp).padding(bottom = 12.dp)) {
                    row.forEachIndexed { c, title ->
                        val index = r * Columns + c
                        Box(Modifier.weight(1f)) {
                            Card(title, client, poster = true, focused = inGrid && index == cursor) {
                                page.row = SectionRow.RELATED
                                moveGrid(index)
                                open(title)
                            }
                        }
                    }
                    repeat(Columns - row.size) { Spacer(Modifier.weight(1f)) }
                }
            }
        }
    }
}
