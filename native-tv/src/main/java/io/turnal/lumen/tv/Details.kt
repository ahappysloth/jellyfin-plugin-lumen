package io.turnal.lumen.tv

import android.view.KeyEvent
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.*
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
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import kotlinx.coroutines.launch

internal enum class SectionRow { HEADER, PLAY, SEASONS, EPISODES, ABOUT, CAST, RELATED }

// Keep the cursor and loaded rows when backing out of a recommendation or the player.
internal class DetailPage(val original: Title, demo: Boolean = false) {
    var action by mutableStateOf<DetailAction?>(null)
    var trailer by mutableStateOf<Trailer?>(null)
    var extraSeasons by mutableStateOf<RequestOffer?>(null)
    var previewStopped by mutableStateOf(false)
    var info by mutableStateOf<TitleInfo?>(null)
    var related by mutableStateOf<List<Title>?>(null)
    var seasons by mutableStateOf<List<Title>?>(null)
    var season by mutableStateOf<Title?>(null)
    var episodes by mutableStateOf<List<Title>?>(null)
    var row by mutableStateOf(if (original.playable || demo) SectionRow.PLAY else SectionRow.HEADER)
    var expanded by mutableStateOf(false)
    val positions = mutableStateMapOf<SectionRow, Int>()

    fun selectSeason(item: Title) {
        if (season != item) {
            episodes = null
            positions[SectionRow.EPISODES] = 0
            season = item
        }
    }
}

@Composable
internal fun Details(page: DetailPage, client: Jellyfin?, library: Library, back: () -> Unit,
                     play: (PlayTarget) -> Unit, open: (Title) -> Unit) {
    when (page.original.kind) {
        "Person" -> return PersonDetails(page, client, back, open)
        "Genre", "BoxSet" -> return CollectionDetails(page, client, back, open)
    }
    val original = page.original
    val loadedInfo = page.info ?: TitleInfo(original)
    val info = if (page.extraSeasons != null) loadedInfo.copy(request = page.extraSeasons) else loadedInfo
    val title = info.title
    val series = title.kind == "Series" && (title.id != null || client == null)
    val canPlay = client == null || title.playable
    val related = page.related ?: info.related
    val sound = LocalPreviewSound.current
    var dialog by remember { mutableStateOf<DetailAction?>(null) }
    var notice by remember { mutableStateOf<String?>(null) }
    var episode by remember { mutableStateOf<Title?>(null) }
    val target = episode ?: title
    val resume = client != null && client.resumePosition(target) > 0
    val preview = !page.previewStopped && library.previewDelay != null && (client == null || page.trailer != null)
    val actions = detailActions(canPlay, resume, client == null || page.trailer != null, preview,
        client != null && title.id != null && page.info != null, info.request)
    val action = page.action?.takeIf { it in actions } ?: actions.firstOrNull()
    LaunchedEffect(series, title.id, title.played) {
        if (series && client != null) episode = optionalSection { client.seriesTarget(title.id!!) }
    }
    val focus = remember { FocusRequester() }
    val scroll = rememberLazyListState()
    val description = rememberScrollState()
    val scope = rememberCoroutineScope()
    LaunchedEffect(Unit) { focus.requestFocus() }
    LaunchedEffect(Unit) {
        if (page.info == null) page.info = if (client == null) demoInfo(original)
            else optionalSection { client.info(original) } ?: TitleInfo(original)
        val loaded = page.info ?: return@LaunchedEffect
        if (client != null && page.trailer == null) {
            page.trailer = optionalSection { client.preview(loaded, library, manual = true) }
        }
    }
    LaunchedEffect(original.catalogPath) {
        // A partially available catalog show still opens its Jellyfin page for playback.
        if (client != null && original.id != null && original.catalogPath != null && original.kind == "Series") {
            page.extraSeasons = optionalSection { client.request(original.catalogPath).requestOffer() }
        }
    }
    val relatedId = if (original.kind == "Episode") info.seriesId else original.id
    LaunchedEffect(relatedId) {
        if (client != null && relatedId != null && page.related == null) {
            page.related = optionalSection { client.related(relatedId) }.orEmpty()
        }
    }
    LaunchedEffect(series) {
        if (series && page.seasons == null) {
            val seasons = if (client == null) (1..2).map { Title("Season $it", "Season", number = it) }
                else optionalSection { client.seasons(title.id!!) }.orEmpty()
            page.seasons = seasons
            page.season = seasons.firstOrNull { it.number > 0 } ?: seasons.firstOrNull()
            page.positions[SectionRow.SEASONS] = seasons.indexOf(page.season).coerceAtLeast(0)
        }
    }
    LaunchedEffect(page.season) {
        val season = page.season ?: return@LaunchedEffect
        if (page.episodes == null) page.episodes = if (client == null) (1..5).map {
            title.copy(name = "Episode $it", kind = "Episode", number = it)
        } else optionalSection { client.episodesOf(title.id!!, season.id!!) }.orEmpty()
    }
    val rows = buildList {
        add(SectionRow.HEADER)
        if (actions.isNotEmpty()) add(SectionRow.PLAY)
        if (!page.seasons.isNullOrEmpty()) add(SectionRow.SEASONS)
        if (!page.episodes.isNullOrEmpty()) add(SectionRow.EPISODES)
        if (title.overview.isNotBlank() || info.genres.isNotEmpty() || info.director.isNotBlank()) add(SectionRow.ABOUT)
        if (info.cast.isNotEmpty()) add(SectionRow.CAST)
        if (related.isNotEmpty()) add(SectionRow.RELATED)
    }
    val sections = rows - SectionRow.PLAY
    val row = page.row.takeIf { it in rows } ?: SectionRow.HEADER
    val header = row == SectionRow.HEADER || row == SectionRow.PLAY
    val index = page.positions[row] ?: 0
    val soundFocused = row == SectionRow.PLAY && action == DetailAction.SOUND
    val inset = with(LocalDensity.current) { 35.dp.roundToPx() }
    LaunchedEffect(row, sections) {
        val target = sections.indexOf(row)
        if (target <= 0) scroll.animateScrollToItem(0)
        else scroll.animateScrollToItem(target, -inset)
    }
    fun activate(choice: DetailAction) {
        page.row = SectionRow.PLAY
        page.action = choice
        when (choice) {
            DetailAction.PLAY, DetailAction.RESTART -> {
                page.previewStopped = true
                play(PlayTarget(target, choice == DetailAction.RESTART))
            }
            DetailAction.TRAILER -> {
                page.previewStopped = true
                play(PlayTarget(Title("${title.name} · Trailer", "Trailer", trailer = page.trailer ?: Trailer())))
            }
            DetailAction.SOUND -> sound.toggle()
            else -> dialog = choice
        }
    }
    fun dismiss() {
        dialog = null
        focus.requestFocus()
    }
    if (client != null) dialog?.let { choice ->
        if (choice == DetailAction.REQUEST && info.request != null) {
            RequestDialog(title.name, info.request, client, ::dismiss) { updated ->
                if (page.extraSeasons != null) page.extraSeasons = updated
                else page.info = info.copy(request = updated)
                notice = if (updated.pending) "Awaiting approval" else "Request sent"
                page.row = SectionRow.HEADER
                page.action = null
                dismiss()
            }
        } else EditDialog(choice, page, client, ::dismiss)
    }
    BackHandler(onBack = back)
    fun select() {
        when (row) {
            SectionRow.HEADER -> back()
            SectionRow.PLAY -> action?.let { activate(it) }
            SectionRow.SEASONS -> page.seasons?.getOrNull(index)?.let(page::selectSeason)
            SectionRow.EPISODES -> page.episodes?.getOrNull(index)?.let { play(PlayTarget(it)) }
            SectionRow.CAST -> info.cast.getOrNull(index)?.asTitle()?.let(open)
            SectionRow.RELATED -> related.getOrNull(index)?.let(open)
            else -> Unit
        }
    }
    fun move(dx: Int) {
        val count = when (row) {
            SectionRow.PLAY -> {
                if (action != null) page.action = actions[(actions.indexOf(action) + dx).coerceIn(actions.indices)]
                return
            }
            SectionRow.SEASONS -> page.seasons.orEmpty().size
            SectionRow.EPISODES -> page.episodes.orEmpty().size
            SectionRow.CAST -> info.cast.size
            SectionRow.RELATED -> related.size
            else -> return
        }
        if (count > 0) page.positions[row] = (index + dx).coerceIn(0, count - 1)
    }
    fun vertical(dy: Int) {
        if (row == SectionRow.ABOUT && (if (dy > 0) description.canScrollForward else description.canScrollBackward)) {
            scope.launch { description.animateScrollTo((description.value + dy * description.viewportSize * 3 / 4)
                .coerceIn(0, description.maxValue)) }
            return
        }
        page.action = null
        page.row = rows[(rows.indexOf(row) + dy).coerceIn(rows.indices)]
    }
    BoxWithConstraints(Modifier.fillMaxSize().background(Ink).focusRequester(focus).onPreviewKeyEvent {
        val event = it.nativeKeyEvent
        if (event.keyCode == KeyEvent.KEYCODE_BACK) {
            if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) back()
            return@onPreviewKeyEvent true
        }
        if (event.handleSelect { select() }) return@onPreviewKeyEvent true
        if (event.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_LEFT -> move(-1)
            KeyEvent.KEYCODE_DPAD_RIGHT -> move(1)
            KeyEvent.KEYCODE_DPAD_UP -> vertical(-1)
            KeyEvent.KEYCODE_DPAD_DOWN -> vertical(1)
            else -> return@onPreviewKeyEvent false
        }
        true
    }.focusable()) {
        val height = maxHeight
        LazyColumn(state = scroll, userScrollEnabled = false, modifier = Modifier.fillMaxSize(),
            contentPadding = PaddingValues(bottom = 48.dp)) {
            items(sections, key = { it.name }) { section ->
                val active = section == row
                val cursor = page.positions[section] ?: 0
                when (section) {
                    SectionRow.HEADER -> Box(Modifier.fillMaxWidth().height(if (sections.size == 1) height else height * .91f)) {
                        Artwork(client, title, large = true)
                        if (header && preview && dialog == null)
                            TrailerPreview(title.copy(trailer = page.trailer), client, 1)
                        Scrim()
                        DetailButton("Back", active, R.drawable.ic_chevron_left, Modifier.padding(start = Gutter, top = 24.dp), back)
                        Column(Modifier.align(Alignment.BottomStart).padding(start = Gutter, bottom = 42.dp, end = Gutter).fillMaxWidth(),
                            verticalArrangement = Arrangement.spacedBy(11.dp)) {
                            Box(Modifier.widthIn(max = 520.dp)) { TitleHeading(title, client) }
                            Text(detailMetadata(info), fontSize = 15.sp, color = Color.White, fontWeight = FontWeight.Medium)
                            if (title.overview.isNotBlank()) Text(title.overview, Modifier.widthIn(max = 520.dp), maxLines = 2, overflow = TextOverflow.Ellipsis,
                                fontSize = 15.sp, lineHeight = 21.sp, color = Color.White)
                            val status = notice ?: if (canPlay) null else info.request?.status ?: "Not in your library"
                            if (status != null) Text(status, color = Color.White, fontSize = 14.sp)
                            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                                val buttons = actions - DetailAction.SOUND
                                val actionScroll = rememberLazyListState()
                                LaunchedEffect(action, buttons) {
                                    val i = buttons.indexOf(action)
                                    if (i >= 0) actionScroll.animateScrollToItem((i - 1).coerceAtLeast(0))
                                }
                                LazyRow(Modifier.weight(1f), state = actionScroll, userScrollEnabled = false,
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    items(buttons) { button ->
                                        val icon = if (button == DetailAction.WATCHED && title.played) R.drawable.ic_check else button.icon
                                        DetailButton(button.caption(title, resume, info.request),
                                            row == SectionRow.PLAY && action == button, icon) { activate(button) }
                                    }
                                }
                                if (preview) PreviewMute(Modifier, soundFocused) {
                                    activate(DetailAction.SOUND)
                                }
                            }
                        }
                    }
                    SectionRow.SEASONS, SectionRow.EPISODES -> {
                        val seasons = section == SectionRow.SEASONS
                        val entries = if (seasons) page.seasons.orEmpty() else page.episodes.orEmpty()
                        DetailStrip(if (seasons) "Seasons" else page.season?.name.orEmpty(), entries.size, cursor) { i ->
                            val item = entries[i]
                            val label = if (seasons) (if (item == page.season) "✓  " else "") + item.name
                                else "E${item.number}   ${item.name}"
                            Box(Modifier.widthIn(max = 320.dp)) {
                                Control(label, active && i == cursor) {
                                    page.row = section
                                    page.positions[section] = i
                                    if (seasons) page.selectSeason(item) else play(PlayTarget(item))
                                }
                            }
                        }
                    }
                    SectionRow.ABOUT -> Column(Modifier.padding(horizontal = Gutter).padding(bottom = 26.dp)) {
                        SectionTitle("About")
                        Column(Modifier.fillMaxWidth().background(if (active) Color.White.copy(.09f) else Color.Transparent,
                            RoundedCornerShape(12.dp)).padding(16.dp).heightIn(max = height * .65f).verticalScroll(description),
                            verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            if (title.overview.isNotBlank()) Text(title.overview, color = Color.White, fontSize = 16.sp, lineHeight = 23.sp)
                            if (info.director.isNotBlank()) Text("Directed by ${info.director}", color = Muted, fontSize = 14.sp)
                            if (info.genres.isNotEmpty()) Text(info.genres.joinToString("  ·  "), color = Muted, fontSize = 14.sp)
                        }
                    }
                    SectionRow.CAST -> DetailStrip("Cast", info.cast.size, cursor) { i ->
                        CastCard(info.cast[i], client, active && i == cursor)
                    }
                    SectionRow.RELATED -> Strip(Shelf("More like this", related), client, cursor, active) { i ->
                        page.positions[section] = i
                        page.row = section
                        open(related[i])
                    }
                    SectionRow.PLAY -> Unit
                }
            }
        }
    }
}

internal fun detailMetadata(info: TitleInfo): String {
    val title = info.title
    val minutes = title.durationMs / 60_000
    val runtime = when {
        title.kind == "Series" || minutes <= 0 -> ""
        minutes < 60 -> "${minutes}m"
        else -> "${minutes / 60}h ${minutes % 60}m"
    }
    return listOf(title.year, title.kind, runtime, info.rating).filter { it.isNotBlank() }.joinToString("   ·   ")
}

@Composable
internal fun DetailButton(label: String, focused: Boolean, icon: Int, modifier: Modifier = Modifier, click: () -> Unit) {
    val foreground = if (focused) Ink else Color.White
    Row(modifier.clip(RoundedCornerShape(8.dp)).background(if (focused) Color.White else ActionFill)
        .semantics { selected = focused }.clickable(onClick = click).height(42.dp).padding(horizontal = 16.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Glyph(icon, foreground)
        Text(label, color = foreground, fontSize = 15.sp, fontWeight = FontWeight.SemiBold)
    }
}

@Composable
internal fun SectionTitle(label: String) {
    Text(label, color = Color.White, fontSize = 19.sp, fontWeight = FontWeight.SemiBold,
        modifier = Modifier.padding(bottom = 10.dp))
}

@Composable
internal fun DetailStrip(label: String, count: Int, cursor: Int, card: @Composable (Int) -> Unit) {
    val state = rememberLazyListState((cursor - 1).coerceAtLeast(0))
    LaunchedEffect(cursor) { state.animateScrollToItem((cursor - 1).coerceAtLeast(0)) }
    Column(Modifier.fillMaxWidth().padding(bottom = 24.dp)) {
        Box(Modifier.padding(start = Gutter)) { SectionTitle(label) }
        LazyRow(state = state, contentPadding = PaddingValues(horizontal = Gutter),
            horizontalArrangement = Arrangement.spacedBy(12.dp), userScrollEnabled = false) {
            items(count) { i -> card(i) }
        }
    }
}

@Composable
internal fun CastCard(person: Person, client: Jellyfin?, focused: Boolean) {
    val loader = LocalArtwork.current
    Column(Modifier.width(118.dp).semantics { selected = focused }, verticalArrangement = Arrangement.spacedBy(3.dp)) {
        Box(Modifier.size(118.dp, 143.dp).border(2.dp, if (focused) Color.White else Color.Transparent,
            RoundedCornerShape(12.dp)).padding(4.dp).clip(RoundedCornerShape(9.dp)).background(Color(0xff262629)),
            contentAlignment = Alignment.Center) {
            Text(person.name.split(' ').take(2).joinToString("") { it.take(1).uppercase() },
                color = Muted, fontWeight = FontWeight.SemiBold, fontSize = 28.sp)
            if (person.photo != null && client != null && loader != null) {
                AsyncImage(model = client.art(person.photo, 220), imageLoader = loader, contentDescription = null,
                    contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
            }
        }
        Text(person.name, color = Color.White, fontSize = 14.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
        Text(person.role, color = Muted, fontSize = 13.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
    }
}
