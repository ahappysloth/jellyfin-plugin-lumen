package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.activity.compose.BackHandler
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.lazy.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.*
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.*
import androidx.compose.ui.graphics.*
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.TextStyle
import coil.compose.AsyncImage
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.*
import androidx.tv.material3.Text

// Opening on key-down lets the new page activate its focused button on the same press's key-up.
internal inline fun handleSelect(code: Int, action: Int, canceled: Boolean, select: () -> Unit): Boolean {
    if (code != KeyEvent.KEYCODE_DPAD_CENTER && code != KeyEvent.KEYCODE_ENTER) return false
    if (action == KeyEvent.ACTION_UP && !canceled) select()
    return true
}

internal inline fun KeyEvent.handleSelect(select: () -> Unit) = handleSelect(keyCode, action, isCanceled, select)

private const val MENU = -2
private const val HERO = -1
internal val HeaderHeight = 66.dp

private enum class HeroAction(val label: String, val icon: Int) {
    PLAY("Play", R.drawable.ic_play), INFO("More info", R.drawable.ic_info),
    NEXT("Next feature", R.drawable.ic_chevron_right), SOUND("Preview volume", R.drawable.ic_volume)
}


@Composable
internal fun Home(initial: Library, client: Jellyfin?, launch: String? = null, consume: () -> Unit = {}, exit: () -> Unit) {
    val poster = remember { PosterSelection() }
    val watch = LocalWatchNext.current
    val pages = remember { mutableStateListOf<DetailPage>() }
    fun open(title: Title) { pages.add(DetailPage(title, demo = client == null)) }
    var playing by remember { mutableStateOf<PlayTarget?>(null) }
    var data by remember(initial) { mutableStateOf(initial) }
    var refresh by remember { mutableIntStateOf(0) }
    LaunchedEffect(refresh, playing) {
        if (refresh == 0 || playing != null || client == null) return@LaunchedEffect
        client.awaitStops()
        // Preserve the hero and current tab while refreshing the membership of Continue Watching.
        val updated = optionalSection { client.homeData() } ?: return@LaunchedEffect
        data = data.copy(shelves = updated.shelves)
    }
    var launcherStart by remember { mutableIntStateOf(0) }
    var account by remember { mutableStateOf(AccountPage.CLOSED) }
    val artwork = rememberArtwork(client)
    val active = pages.isEmpty() && playing == null && account == AccountPage.CLOSED
    LaunchedEffect(launch) {
        if (launch == null || client == null) return@LaunchedEffect
        val id = watch?.item(launch)
        if (id != null) {
            client.awaitStops()
            val item = optionalSection { client.request("Items/$id").libraryTitle() }
            if (item?.playable == true) {
                poster.menu = null
                pages.clear()
                account = AccountPage.CLOSED
                client.reconcile(item)
                launcherStart++
                playing = PlayTarget(item)
            }
        }
        consume()
    }
    val revealing = LocalRevealingHome.current
    LaunchedEffect(watch?.enabled, revealing) {
        // A launcher shortcut can already be playing while the veil lifts. Its player owns that slot.
        if (!revealing && watch?.enabled == true) data.shelves.firstOrNull { it.continuing }?.titles
            ?.filter { it.canSeedWatchNext(playing?.title) }
            ?.map { it.copy(positionMs = client?.resumePosition(it) ?: it.positionMs) }
            ?.filter { canContinue(it.positionMs, it.durationMs) }?.take(5)?.asReversed()?.forEach {
                watch.record(it, it.positionMs, it.durationMs, false, null)
            }
    }
    val badges = requestBadges(client, active && !revealing)
    if (!revealing && active && client != null && poster.menu == null) NativeUpdates()
    CompositionLocalProvider(LocalArtwork provides artwork, LocalPreviewSound provides remember { PreviewSound() },
        LocalPoster provides poster, LocalBadges provides badges) {
        // Cache the stationary page only during the lift so each frame can reuse the artwork.
        val pageLayer = if (revealing) Modifier.graphicsLayer { compositingStrategy = CompositingStrategy.Offscreen }
            else Modifier
        Box(Modifier.fillMaxSize().then(pageLayer).onPreviewKeyEvent { playing == null && poster.intercept(it.nativeKeyEvent) }) {
            Browser(data, client, active, open = ::open, play = { playing = PlayTarget(it) },
                account = { account = AccountPage.MENU })
            if (account != AccountPage.CLOSED) {
                Account(account, client, pages.isEmpty() && playing == null, { account = it }, ::open, exit)
            }
            pages.lastOrNull()?.let { page ->
                if (playing == null) key(page) {
                    Details(page, client, data, back = { pages.removeAt(pages.lastIndex) },
                        play = { playing = it }, open = ::open)
                }
            }
        }
        playing?.let { target ->
            key(launcherStart) {
                Playback(target, client) {
                    playing = null
                    if (target.title.kind != "Trailer") {
                        pages.lastOrNull()?.apply {
                            info = null
                            episodes = null
                        }
                        refresh++
                    }
                }
            }
        }
        poster.menu?.let { item ->
            PosterMenu(item, client, close = { poster.menu = null },
                play = { poster.menu = null; playing = PlayTarget(item) },
                open = { poster.menu = null; open(item) })
        }
    }
}

@Composable
private fun Browser(data: Library, client: Jellyfin?, active: Boolean,
                    open: (Title) -> Unit, play: (Title) -> Unit, account: () -> Unit) {
    val focus = remember { FocusRequester() }
    val last = data.shelves.lastIndex
    var row by remember { mutableIntStateOf(HERO) }
    var resume by remember { mutableIntStateOf(HERO) }
    SideEffect {
        if (row > last) row = last
        if (resume > last) resume = last
    }
    var feature by remember { mutableIntStateOf(0) }
    var action by remember { mutableIntStateOf(0) }
    val sound = LocalPreviewSound.current
    val positions = remember { mutableStateMapOf<Int, Int>() }
    fun column(index: Int) = (positions[index] ?: 0).coerceAtMost(data.shelves[index].titles.lastIndex)
    var libraries by remember { mutableStateOf(if (client == null) sampleCollections else emptyList()) }
    LaunchedEffect(client, row == MENU) {
        if (client != null && libraries.isEmpty()) libraries = try {
            client.libraries()
        } catch (cancel: kotlinx.coroutines.CancellationException) {
            throw cancel
        } catch (_: Exception) { emptyList() }
    }
    val shortcuts = remember(libraries) { headerTabs(libraries) }
    var tab by remember { mutableStateOf(shortcuts.first()) }
    // Jellyfin can add the user's library tabs while the remote is already in the menu.
    var highlighted by remember { mutableStateOf(tab) }
    val home = tab.section == Section.HOME
    val title = data.featured[feature]
    val hasTrailer = data.previewDelay != null && (client == null || title.trailer != null)
    val heroButtons = remember(client, title, data.featured.size, hasTrailer) {
        buildList {
            if (client == null || title.playable) add(HeroAction.PLAY)
            add(HeroAction.INFO)
            if (data.featured.size > 1) add(HeroAction.NEXT)
            if (hasTrailer) add(HeroAction.SOUND)
        }
    }
    fun toMenu() {
        if (row != MENU) resume = row
        row = MENU
        highlighted = tab
    }
    fun select() {
        when (row) {
            MENU -> {
                val chosen = highlighted
                if (chosen.section == Section.ACCOUNT) account()
                else {
                    tab = chosen
                    row = HERO
                }
            }
            HERO -> when (heroButtons[action]) {
                HeroAction.PLAY -> play(title)
                HeroAction.INFO -> open(title)
                HeroAction.SOUND -> sound.toggle()
                HeroAction.NEXT -> { feature = (feature + 1) % data.featured.size; action = 0 }
            }
            else -> open(data.shelves[row].titles[column(row)])
        }
    }
    fun move(dx: Int) {
        when (row) {
            MENU -> highlighted = shortcuts[(shortcuts.indexOf(highlighted) + dx).coerceIn(shortcuts.indices)]
            HERO -> action = (action + dx).coerceIn(heroButtons.indices)
            else -> {
                val next = column(row) + dx
                if (next < 0) toMenu()
                else positions[row] = next.coerceAtMost(data.shelves[row].titles.lastIndex)
            }
        }
    }

    BackHandler(enabled = active) { toMenu() }
    LaunchedEffect(active, home, row == MENU) {
        if (active && (home || row == MENU)) focus.requestFocus()
    }
    BoxWithConstraints(Modifier.fillMaxSize().background(Ink)
        .focusRequester(focus).onPreviewKeyEvent {
        val key = it.nativeKeyEvent
        if (!active) return@onPreviewKeyEvent false
        // Compose can use Back to move focus to the grid's parent before BackHandler sees it.
        if (key.keyCode == KeyEvent.KEYCODE_BACK && (home || row == MENU || tab.section == Section.SEARCH)) {
            if (key.action == KeyEvent.ACTION_UP && !key.isCanceled) toMenu()
            return@onPreviewKeyEvent true
        }
        if (!home && row != MENU) return@onPreviewKeyEvent false
        if (key.handleSelect { select() }) return@onPreviewKeyEvent true
        if (key.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        when (key.keyCode) {
            KeyEvent.KEYCODE_DPAD_LEFT -> move(-1)
            KeyEvent.KEYCODE_DPAD_RIGHT -> move(1)
            KeyEvent.KEYCODE_DPAD_UP -> if (row <= HERO) toMenu() else row--
            KeyEvent.KEYCODE_DPAD_DOWN -> row = if (row == MENU) resume else (row + 1).coerceAtMost(data.shelves.lastIndex)
            else -> return@onPreviewKeyEvent false
        }
        true
    }.focusable(enabled = active)) {
        if (!home) key(tab) { Browse(tab, client, active, row == MENU, ::toMenu, open) }
        if (!active) return@BoxWithConstraints
        val heroHeight = (maxHeight * .84f).coerceAtLeast(350.dp)
        val destination = (if (row == MENU) resume else row).coerceAtMost(last)
        // Even the compact shelves occupy at least 190 dp including the labels and gutter.
        val visible = kotlin.math.ceil((maxHeight - HeaderHeight) / 190.dp).toInt().coerceAtLeast(2)
        if (home) HomeRows(destination, data.shelves.lastIndex, visible) { i ->
            if (i == HERO) {
                Box(Modifier.fillMaxWidth().height(heroHeight)) {
                    Artwork(client, title, large = true)
                    if (hasTrailer && row == HERO) {
                        key(title) { TrailerPreview(title, client, data.previewDelay!!) }
                    }
                    Scrim()
                    Column(Modifier.align(Alignment.BottomStart).padding(start = Gutter, bottom = 48.dp).width(520.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        TitleHeading(title, client)
                        Metadata(title)
                        if (title.overview.isNotBlank()) Text(title.overview, color = Color.White,
                            fontSize = 15.sp, fontWeight = FontWeight.Medium, lineHeight = 22.sp,
                            maxLines = 2, overflow = TextOverflow.Ellipsis)
                        Row(Modifier.padding(top = 6.dp), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                            heroButtons.filterNot { it == HeroAction.SOUND }.forEachIndexed { i, button ->
                                HeroButton(button, row == HERO && action == i) {
                                    row = HERO
                                    action = i
                                    select()
                                }
                            }
                        }
                    }
                    if (hasTrailer) {
                        PreviewMute(Modifier.align(Alignment.BottomEnd).padding(end = Gutter, bottom = 86.dp),
                            row == HERO && heroButtons[action] == HeroAction.SOUND) {
                            row = HERO
                            action = heroButtons.lastIndex
                            sound.toggle()
                        }
                    }
                    if (data.featured.size > 1) {
                        Row(Modifier.align(Alignment.BottomEnd).padding(end = Gutter, bottom = 66.dp),
                            horizontalArrangement = Arrangement.spacedBy(7.dp)) {
                            repeat(data.featured.size) { i ->
                                Box(Modifier.size(if (i == feature) 30.dp else 13.dp, 3.dp)
                                    .background(Color.White.copy(alpha = if (i == feature) 1f else .35f), RoundedCornerShape(2.dp)))
                            }
                        }
                    }
                }
            } else {
                val shelf = data.shelves[i]
                Strip(shelf, client, column(i), row == i) { j ->
                    row = i
                    positions[i] = j
                    open(shelf.titles[j])
                }
            }
        }
        val scrolled = destination != HERO
        Box(Modifier.fillMaxWidth().height(HeaderHeight).background(
            Brush.verticalGradient(listOf(if (!home || scrolled) Ink else Color.Black.copy(.58f),
                if (!home || scrolled) Ink else Color.Transparent))
        ).padding(horizontal = Gutter), contentAlignment = Alignment.Center) {
            Box(Modifier.align(Alignment.CenterStart)) { Brand() }
            val navScroll = rememberScrollState()
            Row(Modifier.widthIn(max = this@BoxWithConstraints.maxWidth - 320.dp).background(Color(0xe60c0c0c), RoundedCornerShape(12.dp))
                .border(1.dp, Color.White.copy(.08f), RoundedCornerShape(12.dp)).padding(5.dp).horizontalScroll(navScroll),
                horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                shortcuts.forEach { entry ->
                    NavItem(entry, row == MENU && highlighted == entry, row != MENU && tab == entry) {
                        row = MENU
                        highlighted = entry
                        select()
                    }
                }
            }
            if (client == null) Text("Demo", Modifier.align(Alignment.CenterEnd), color = Muted, fontSize = 12.sp)
        }
    }
}

@Composable
private fun NavItem(item: Tab, focused: Boolean, active: Boolean, click: () -> Unit) {
    val bg = when { focused -> Color.White; active -> Color.White.copy(.1f); else -> Color.Transparent }
    val color = when { focused -> Ink; active -> Color.White; else -> Muted }
    val iconOnly = item.section == Section.SEARCH || item.section == Section.ACCOUNT
    val reveal = remember { androidx.compose.foundation.relocation.BringIntoViewRequester() }
    LaunchedEffect(focused) { if (focused) reveal.bringIntoView() }
    Row(Modifier.bringIntoViewRequester(reveal).clip(RoundedCornerShape(if (focused) 24.dp else 9.dp)).background(bg)
        .semantics { selected = focused; if (iconOnly) contentDescription = item.label }
        .clickable(onClick = click).padding(horizontal = if (iconOnly) 10.dp else 13.dp).height(36.dp),
        horizontalArrangement = Arrangement.spacedBy(7.dp), verticalAlignment = Alignment.CenterVertically) {
        Glyph(item.icon, color)
        if (!iconOnly) Text(item.label, color = color, fontSize = 14.sp,
            fontWeight = if (focused || active) FontWeight.SemiBold else FontWeight.Medium)
    }
}

@Composable
private fun HeroButton(button: HeroAction, focused: Boolean, click: () -> Unit) {
    val primary = button == HeroAction.PLAY
    val color = if (primary) Ink else Color.White
    Row(Modifier.border(2.dp, if (focused) Color.White else Color.Transparent, RoundedCornerShape(11.dp))
        .padding(4.dp).clip(RoundedCornerShape(8.dp)).background(if (primary) Color.White else ActionFill)
        .semantics { selected = focused }.clickable(onClick = click).height(40.dp).padding(horizontal = 16.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Glyph(button.icon, color)
        Text(button.label, color = color, fontSize = 14.sp, fontWeight = FontWeight.SemiBold)
    }
}

@Composable
internal fun Metadata(title: Title, compact: Boolean = false) {
    Text(listOf(title.year, if (title.kind == "BoxSet") "Collection" else title.kind).filter { it.isNotEmpty() }.joinToString("   ·   "),
        color = if (compact) Muted else Color.White, fontSize = if (compact) 12.sp else 14.sp,
        fontWeight = FontWeight.Medium, maxLines = 1)
}

@Composable
internal fun Strip(shelf: Shelf, client: Jellyfin?, position: Int, selectedRow: Boolean, open: (Int) -> Unit) {
    val scroll = rememberLazyListState(initialFirstVisibleItemIndex = (position - 1).coerceAtLeast(0))
    val selected = rememberUpdatedState(if (selectedRow) position else -1)
    if (selectedRow) PreloadArt(client, shelf, position, scroll)
    LaunchedEffect(position) {
        val target = (position - 1).coerceAtLeast(0)
        if (scroll.firstVisibleItemIndex != target || scroll.firstVisibleItemScrollOffset != 0)
            scroll.animateScrollToItem(target)
    }
    Column(Modifier.fillMaxWidth().padding(bottom = 24.dp)) {
        Text(shelf.name, Modifier.padding(start = Gutter, bottom = 8.dp), color = Color(0xfff2f2f2),
            fontWeight = FontWeight.SemiBold, fontSize = 19.sp, letterSpacing = (-.3).sp)
        LazyRow(state = scroll, userScrollEnabled = false, horizontalArrangement = Arrangement.spacedBy(6.dp),
            contentPadding = PaddingValues(horizontal = Gutter - 4.dp)) {
            itemsIndexed(shelf.titles) { i, item ->
                val focused by remember(i) { derivedStateOf { selected.value == i } }
                Row {
                    if (shelf.ranked) Rank(i + 1, focused)
                    Card(item, client, shelf.ranked, focused) { open(i) }
                }
            }
        }
    }
}

@Composable
private fun Rank(number: Int, focused: Boolean) {
    val gradient = remember(focused) {
        Brush.verticalGradient(.17f to Color.White, .4f to Color.White.copy(.84f),
            .83f to if (focused) Accent else Color.White.copy(.12f))
    }
    Box(Modifier.height(202.dp).padding(end = 5.dp), contentAlignment = Alignment.BottomStart) {
        Text(number.toString(), style = TextStyle(brush = gradient, fontFamily = Inter,
            fontSize = 110.sp, letterSpacing = if (number > 9) (-11).sp else (-6).sp,
            fontWeight = FontWeight.SemiBold), modifier = Modifier.offset(y = 18.dp))
    }
}

@Composable
internal fun Card(item: Title, client: Jellyfin?, poster: Boolean, focused: Boolean, onClick: () -> Unit) {
    val selection = LocalPoster.current
    if (focused && selection != null) DisposableEffect(item) {
        selection.focused = item
        onDispose { if (selection.focused === item) selection.focused = null }
    }
    val art = if (poster) CardArt.POSTER else CardArt.WIDE
    val width = art.width.dp
    val height = art.height.dp
    val zoom by animateFloatAsState(if (focused) CardZoom else 1f, tween(160), label = "artwork")
    Column(Modifier.width(width + 8.dp).semantics { selected = focused }.clickable(onClick = onClick)) {
        val outline = if (focused) Modifier.border(2.dp, Color.White, RoundedCornerShape(13.dp)) else Modifier
        Box(outline
            .padding(4.dp).size(width, height).clip(RoundedCornerShape(10.dp))) {
            Box(Modifier.fillMaxSize().graphicsLayer { scaleX = zoom; scaleY = zoom }) {
                Artwork(client, item, poster = poster)
            }
            val loader = LocalArtwork.current
            if (!poster && item.logo != null && loader != null && client != null) {
                AsyncImage(model = client.art(item.logo, 260), imageLoader = loader, contentDescription = null,
                    modifier = Modifier.align(Alignment.BottomCenter).padding(bottom = 16.dp).size(128.dp, 46.dp))
            }
            PosterBadge(item)
            val position = client?.resumePosition(item) ?: item.positionMs
            if (item.durationMs > 0 && position > 0) {
                Box(Modifier.align(Alignment.BottomStart).fillMaxWidth().height(3.dp).background(Color.White.copy(.25f))) {
                    val progress = (position.toFloat() / item.durationMs).coerceIn(0f, 1f)
                    Box(Modifier.fillMaxHeight().fillMaxWidth(progress).background(Accent))
                }
            }
        }
        Column(Modifier.padding(horizontal = 6.dp, vertical = 3.dp)) {
            Text(item.name, color = Color(0xfff2f2f2), fontSize = 14.sp, fontWeight = FontWeight.Medium,
                maxLines = 1, overflow = TextOverflow.Ellipsis)
            Metadata(item, compact = true)
        }
    }
}
