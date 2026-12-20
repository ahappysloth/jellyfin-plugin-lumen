package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.lazy.grid.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.*
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException

internal const val Columns = 6

// A series has no playback position of its own. Jellyfin records progress on episodes.
internal fun Filter.nextFor(collection: Collection?): Filter {
    val next = Filter.entries[(ordinal + 1) % Filter.entries.size]
    return if (next == Filter.STARTED && collection?.kind != "Movie") Filter.PLAYED else next
}

internal enum class Section { HOME, LIBRARY, FAVORITES, SEARCH, ACCOUNT }
internal data class Tab(val label: String, val section: Section, val icon: Int, val collection: Collection? = null)

internal fun headerTabs(libraries: List<Collection>) = buildList {
    add(Tab("Home", Section.HOME, R.drawable.ic_home))
    libraries.forEach {
        add(Tab(it.label, Section.LIBRARY, if (it.kind == "Movie") R.drawable.ic_film else R.drawable.ic_tv, it))
    }
    add(Tab("Favorites", Section.FAVORITES, R.drawable.ic_heart))
    add(Tab("Search", Section.SEARCH, R.drawable.ic_search))
    add(Tab("Account", Section.ACCOUNT, R.drawable.ic_user))
}

internal enum class Tool { SORT, FILTER, GENRE, YEAR, RATING, SHOW }

internal fun browseTools(library: Boolean, boxSets: Boolean, facets: Facets) = buildList {
    add(Tool.SORT)
    if (!boxSets) {
        add(Tool.FILTER)
        if (facets.genres.isNotEmpty()) add(Tool.GENRE)
        if (facets.decades.isNotEmpty()) add(Tool.YEAR)
        if (facets.ratings.isNotEmpty()) add(Tool.RATING)
    }
    if (library) add(Tool.SHOW)
}

// Null is "All": the first chip of every facet clears it.
internal fun facetOptions(tool: Tool, facets: Facets): List<String?> = listOf<String?>(null) + when (tool) {
    Tool.GENRE -> facets.genres
    Tool.YEAR -> facets.decades.flatMap { decade ->
        listOf(decade.toString()) + facets.years.filter { it / 10 * 10 == decade }.map { "year:$it" }
    }
    Tool.RATING -> facets.ratings
    else -> emptyList()
}

internal fun facetValue(tool: Tool, narrow: Narrow) = when (tool) {
    Tool.GENRE -> narrow.genre
    Tool.YEAR -> narrow.year?.let { "year:$it" } ?: narrow.decade?.toString()
    Tool.RATING -> narrow.rating
    else -> null
}

internal fun Narrow.with(tool: Tool, value: String?) = when (tool) {
    Tool.GENRE -> copy(genre = value)
    Tool.YEAR -> copy(decade = value?.toIntOrNull(), year = value?.substringAfter("year:", "")?.toIntOrNull())
    Tool.RATING -> copy(rating = value)
    else -> this
}

internal fun facetLabel(tool: Tool, value: String?) = when (tool) {
    Tool.GENRE -> value ?: "All genres"
    Tool.YEAR -> value?.toIntOrNull()?.let(::decadeLabel) ?: value?.removePrefix("year:") ?: "All years"
    Tool.RATING -> value ?: "All ratings"
    else -> value.orEmpty()
}

private fun toolLabel(tool: Tool, sort: Sort, filter: Filter, narrow: Narrow, boxSets: Boolean) = when (tool) {
    Tool.SORT -> "Sort · ${sort.label}"
    Tool.FILTER -> "Filter · ${filter.label}"
    Tool.GENRE -> "Genre · ${facetLabel(tool, narrow.genre)}"
    Tool.YEAR -> "Year · ${facetLabel(tool, facetValue(tool, narrow))}"
    Tool.RATING -> "Rating · ${facetLabel(tool, narrow.rating)}"
    Tool.SHOW -> "Show · ${if (boxSets) "Collections" else "Titles"}"
}

@Composable
internal fun Browse(tab: Tab, client: Jellyfin?, visible: Boolean, inMenu: Boolean, toMenu: () -> Unit, open: (Title) -> Unit) {
    if (tab.section == Section.SEARCH) {
        Search(client, visible, inMenu, toMenu, open)
        return
    }
    val focus = remember { FocusRequester() }
    val grid = rememberLazyGridState()
    val toolRow = rememberLazyListState()
    val chips = rememberLazyListState()
    var selected by remember { mutableIntStateOf(0) }
    var items by remember { mutableStateOf(emptyList<Title>()) }
    var total by remember { mutableIntStateOf(0) }
    var loading by remember { mutableStateOf(true) }
    var error by remember { mutableStateOf(false) }
    var nextOffset by remember { mutableStateOf<Int?>(null) }
    var start by remember { mutableIntStateOf(0) }
    var tool by remember { mutableIntStateOf(-1) }
    var choosing by remember { mutableIntStateOf(-1) }
    var sort by remember { mutableStateOf(Sort.TITLE) }
    var filter by remember { mutableStateOf(Filter.ALL) }
    var narrow by remember { mutableStateOf(Narrow()) }
    var boxSets by remember { mutableStateOf(false) }
    var facets by remember { mutableStateOf(Facets()) }
    var retry by remember { mutableIntStateOf(0) }
    val tools = browseTools(tab.section == Section.LIBRARY, boxSets, facets)
    val current = tools.getOrNull(tool)
    val options = current?.let { facetOptions(it, facets) }.orEmpty()
    fun restart() {
        start = 0
        selected = 0
        items = emptyList()
        nextOffset = null
        total = 0
    }
    fun activate(index: Int) {
        tool = index
        when (val chosen = tools[index]) {
            Tool.SORT -> { sort = Sort.entries[(sort.ordinal + 1) % Sort.entries.size]; restart() }
            Tool.FILTER -> { filter = filter.nextFor(tab.collection); restart() }
            Tool.SHOW -> { boxSets = !boxSets; restart() }
            else -> choosing = facetOptions(chosen, facets).indexOf(facetValue(chosen, narrow)).coerceAtLeast(0)
        }
    }
    fun choose(index: Int) {
        val chosen = current ?: return
        val next = narrow.with(chosen, options.getOrNull(index))
        choosing = -1
        if (next != narrow) {
            narrow = next
            restart()
        }
    }

    LaunchedEffect(tab) {
        facets = if (client == null) sampleFacets() else optionalSection { client.facets(tab.collection) } ?: Facets()
    }
    LaunchedEffect(start, retry, sort, filter, narrow, boxSets) {
        loading = true
        error = false
        try {
            val favorites = tab.section == Section.FAVORITES
            val shownFilter = if (boxSets) Filter.ALL else filter
            val shownNarrow = if (boxSets) Narrow() else narrow
            val page = client?.browse(tab.collection, favorites, "", start, sort, shownFilter, shownNarrow, boxSets)
                ?: if (boxSets) Page(emptyList(), 0)
                else samplePage(tab.collection, favorites, "", sort, shownFilter).narrowed(shownNarrow)
            items = if (start == 0) page.items else items + page.items
            nextOffset = page.nextOffset(start)
            total = nextOffset?.let { items.size + page.total - it } ?: items.size
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (_: Exception) {
            error = true
        }
        loading = false
    }
    LaunchedEffect(selected, nextOffset) {
        if (selected >= items.size - 12 && !error) nextOffset?.let { start = it }
    }
    LaunchedEffect(tools.size) { if (tool > tools.lastIndex) tool = tools.lastIndex }
    if (!visible) return
    LaunchedEffect(inMenu) {
        if (inMenu) choosing = -1 else focus.requestFocus()
    }
    LaunchedEffect(tool) { if (tool >= 0) toolRow.animateScrollToItem((tool - 1).coerceAtLeast(0)) }
    LaunchedEffect(choosing) { if (choosing >= 0) chips.animateScrollToItem((choosing - 1).coerceAtLeast(0)) }
    Column(Modifier.fillMaxSize().padding(top = HeaderHeight)
        .focusRequester(focus).onPreviewKeyEvent {
            val event = it.nativeKeyEvent
            if (inMenu) return@onPreviewKeyEvent false
            if (event.keyCode == KeyEvent.KEYCODE_BACK) {
                if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) {
                    if (choosing >= 0) choosing = -1 else toMenu()
                }
                return@onPreviewKeyEvent true
            }
            if (event.handleSelect {
                when {
                    choosing >= 0 -> choose(choosing)
                    tool >= 0 -> activate(tool)
                    error -> retry++
                    else -> items.getOrNull(selected)?.let(open)
                }
            }) return@onPreviewKeyEvent true
            if (event.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
            if (choosing >= 0) {
                when (event.keyCode) {
                    KeyEvent.KEYCODE_DPAD_LEFT -> choosing = (choosing - 1).coerceAtLeast(0)
                    KeyEvent.KEYCODE_DPAD_RIGHT -> choosing = (choosing + 1).coerceAtMost(options.lastIndex)
                    KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN -> choosing = -1
                    else -> return@onPreviewKeyEvent false
                }
                return@onPreviewKeyEvent true
            }
            if (tool >= 0) {
                when (event.keyCode) {
                    KeyEvent.KEYCODE_DPAD_LEFT -> if (tool > 0) tool-- else toMenu()
                    KeyEvent.KEYCODE_DPAD_RIGHT -> tool = (tool + 1).coerceAtMost(tools.lastIndex)
                    KeyEvent.KEYCODE_DPAD_UP -> toMenu()
                    KeyEvent.KEYCODE_DPAD_DOWN -> if (items.isNotEmpty() || error) tool = -1
                    else -> return@onPreviewKeyEvent false
                }
                return@onPreviewKeyEvent true
            }
            when (event.keyCode) {
                KeyEvent.KEYCODE_DPAD_UP -> if (selected >= Columns) selected -= Columns else tool = 0
                KeyEvent.KEYCODE_DPAD_DOWN -> if ((selected / Columns + 1) * Columns < items.size)
                    selected = (selected + Columns).coerceAtMost(items.lastIndex)
                KeyEvent.KEYCODE_DPAD_LEFT -> if (selected % Columns > 0) selected-- else toMenu()
                KeyEvent.KEYCODE_DPAD_RIGHT -> if (selected % Columns != Columns - 1 && selected < items.lastIndex) selected++
                else -> return@onPreviewKeyEvent false
            }
            true
        }.focusable()) {
        Row(Modifier.padding(horizontal = Gutter, vertical = 10.dp), verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(16.dp)) {
            Heading(tab.label)
            if (total > 0) Text(if (total == 1) "1 title" else "$total titles", color = Muted, fontSize = 15.sp)
        }
        LazyRow(state = toolRow, userScrollEnabled = false, horizontalArrangement = Arrangement.spacedBy(10.dp),
            contentPadding = PaddingValues(horizontal = Gutter)) {
            itemsIndexed(tools) { i, entry ->
                Control(toolLabel(entry, sort, filter, narrow, boxSets), !inMenu && tool == i && choosing < 0) { activate(i) }
            }
        }
        if (choosing >= 0 && current != null) {
            LazyRow(state = chips, userScrollEnabled = false, horizontalArrangement = Arrangement.spacedBy(8.dp),
                contentPadding = PaddingValues(horizontal = Gutter, vertical = 12.dp)) {
                itemsIndexed(options) { i, value ->
                    val mark = if (value == facetValue(current, narrow)) "✓  " else ""
                    Control(mark + facetLabel(current, value), !inMenu && i == choosing) { choose(i) }
                }
            }
        } else Spacer(Modifier.height(12.dp))
        when {
            error -> Text("Couldn’t load titles. Press OK to retry.", Modifier.padding(start = Gutter), color = Color.White)
            items.isEmpty() -> Text(when {
                loading -> "Loading…"
                boxSets -> "No collections in this library"
                narrow != Narrow() || filter != Filter.ALL -> "No titles match these filters"
                else -> "No titles found"
            }, Modifier.padding(start = Gutter), color = Muted)
            else -> {
                LaunchedEffect(selected) {
                    val visibleItems = grid.layoutInfo.visibleItemsInfo
                    val card = visibleItems.find { it.index == selected }
                    if (card == null || card.offset.y < 0 || card.offset.y + card.size.height > grid.layoutInfo.viewportEndOffset)
                        grid.animateScrollToItem(selected)
                }
                LazyVerticalGrid(GridCells.Fixed(Columns), state = grid, userScrollEnabled = false,
                    contentPadding = PaddingValues(horizontal = Gutter - 4.dp, vertical = 8.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    itemsIndexed(items) { index, title ->
                        Card(title, client, poster = true, focused = !inMenu && tool < 0 && selected == index) {
                            selected = index
                            tool = -1
                            choosing = -1
                            open(title)
                        }
                    }
                }
            }
        }
    }
}
