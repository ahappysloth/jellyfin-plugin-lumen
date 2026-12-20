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
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import org.json.JSONObject
import kotlin.math.roundToInt

internal enum class AccountPage { CLOSED, MENU, REQUESTS, HISTORY, TRACKS, PROFILES, SHARING, UPDATES, DISCONNECT }

@Composable
internal fun Account(page: AccountPage, client: Jellyfin?, visible: Boolean, go: (AccountPage) -> Unit,
                     open: (Title) -> Unit, exit: () -> Unit) {
    if (page == AccountPage.REQUESTS && client != null) {
        MyRequests(client, visible, open) { go(AccountPage.MENU) }
        return
    }
    if (page == AccountPage.HISTORY && client != null) {
        WatchHistory(client, visible, open) { go(AccountPage.MENU) }
        return
    }
    if (!visible) return
    val profiles = LocalProfiles.current
    val watch = LocalWatchNext.current
    fun menu() = go(AccountPage.MENU)
    when (page) {
        AccountPage.TRACKS -> if (client != null) return TrackDefaultsPage(client, ::menu)
        AccountPage.UPDATES -> return NativeUpdatePage(::menu)
        AccountPage.PROFILES -> if (profiles != null)
            return ProfilePicker(profiles.profiles, profiles.current, ::menu, profiles.select)
        AccountPage.SHARING -> if (watch != null) {
            BackHandler { menu() }
            Welcome {
                Heading("Continue Watching on TV Home")
                Text("Share this profile’s titles, artwork and progress with the TV launcher. Anyone using the TV may see them.",
                    modifier = Modifier.widthIn(max = 560.dp), color = Muted)
                Text(if (watch.unavailable) "The launcher provider is unavailable." else
                    "Some launchers hide suggestions from sideloaded apps.", color = Muted)
                Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                    Action(if (watch.enabled) "Turn off" else "Turn on", first = true) { watch.toggle() }
                    Action("Back", click = ::menu)
                }
            }
            return
        }
        else -> Unit
    }
    val confirm = page == AccountPage.DISCONNECT || client == null
    fun back() = go(if (confirm && client != null) AccountPage.MENU else AccountPage.CLOSED)
    BackHandler { back() }
    Welcome {
        if (confirm) {
            Heading(if (client == null) "Demo account" else "Disconnect this profile?")
            Text(if (client == null) "Explore the sample library offline." else "Remove your saved sign-in from this app.", color = Muted)
            Row(horizontalArrangement = Arrangement.spacedBy(16.dp)) {
                Action("Cancel", first = true, click = ::back)
                Action(if (client == null) "Exit demo" else "Disconnect", click = exit)
            }
        } else {
            Heading(profiles?.current?.name ?: "Account")
            Action("My Requests", first = true, icon = R.drawable.ic_film) { go(AccountPage.REQUESTS) }
            Action("Watch History") { go(AccountPage.HISTORY) }
            Action("Audio and subtitles") { go(AccountPage.TRACKS) }
            Action("Switch profile") { go(AccountPage.PROFILES) }
            Action("TV Home · " + if (watch?.enabled == true) "On" else "Off") { go(AccountPage.SHARING) }
            Action("App updates") { go(AccountPage.UPDATES) }
            Row(horizontalArrangement = Arrangement.spacedBy(16.dp)) {
                Action("Back", icon = R.drawable.ic_chevron_left, click = ::back)
                Action("Disconnect") { go(AccountPage.DISCONNECT) }
            }
        }
    }
}

internal enum class RequestFilter(val label: String) {
    ALL("All"), PENDING("Pending"), QUEUED("Queued"), DOWNLOADING("Downloading"),
    READY("Ready"), DECLINED("Declined"), FAILED("Failed")
}

internal fun requestFilter(status: String) = when (status) {
    "Requested" -> RequestFilter.PENDING
    "Processing" -> RequestFilter.DOWNLOADING
    else -> RequestFilter.entries.firstOrNull { it != RequestFilter.ALL && it.label == status }
}

internal fun timeLeft(seconds: Long): String {
    val minutes = (seconds / 60.0).roundToInt()
    val days = (minutes / 1440.0).roundToInt()
    return when {
        seconds < 60 -> "< 1 min left"
        minutes < 60 -> "$minutes min left"
        minutes < 1440 -> "${minutes / 60} hr ${minutes % 60} min left"
        days == 1 -> "1 day left"
        else -> "$days days left"
    }
}

internal data class MyRequest(val key: String, val title: Title, val status: String, val percent: Int?,
                              val seconds: Long?, val done: Int, val episodes: Int) {
    val filter = requestFilter(status)
    val label = filter?.label ?: status.ifBlank { "Unknown" }
    val detail = when (status) {
        "Queued" -> "Waiting to download"
        "Processing" -> "Adding to your library"
        "Downloading" -> listOfNotNull(
            if (episodes > 0) "$done of $episodes episodes" else percent?.let { "$it%" },
            seconds?.let(::timeLeft)
        ).joinToString("  ·  ")
        else -> ""
    }
}

internal fun myRequests(data: JSONObject) = data.objects("Requests").mapNotNull { request ->
    val item = request.optJSONObject("Item") ?: return@mapNotNull null
    val title = item.catalogTitle()
    val key = item.text("Key").ifBlank { title.catalogPath ?: title.id ?: return@mapNotNull null }
    MyRequest(key, title, request.text("Status"),
        request.optDouble("Percent").takeIf { it.isFinite() }?.toInt()?.coerceIn(0, 100),
        request.optLong("SecondsLeft", -1).takeIf { it >= 0 },
        request.optInt("EpisodesDone"), request.optInt("EpisodesTotal"))
}.distinctBy { it.key }

internal fun refreshDelay(requests: List<MyRequest>): Long? = when {
    requests.any { it.filter == RequestFilter.DOWNLOADING } -> 10_000L
    requests.any { it.filter == RequestFilter.QUEUED || it.filter == RequestFilter.PENDING } -> 45_000L
    else -> null
}

internal suspend fun Jellyfin.mine() = myRequests(request("Lumen/Requests/Mine"))

@Composable
private fun MyRequests(client: Jellyfin, visible: Boolean, open: (Title) -> Unit, back: () -> Unit) {
    var requests by remember { mutableStateOf<List<MyRequest>?>(null) }
    var error by remember { mutableStateOf<String?>(null) }
    var refresh by remember { mutableIntStateOf(0) }
    var filter by remember { mutableStateOf(RequestFilter.ALL) }
    var highlighted by remember { mutableStateOf(RequestFilter.ALL) }
    var selectedKey by remember { mutableStateOf<String?>(null) }
    var onRefresh by remember { mutableStateOf(false) }
    val list = rememberLazyListState()
    val chips = rememberLazyListState()
    if (!visible) return
    val state by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    LaunchedEffect(refresh, state) {
        if (state != Lifecycle.State.RESUMED) return@LaunchedEffect
        while (true) {
            try {
                val result = client.mine()
                requests = result
                error = null
                delay(refreshDelay(result) ?: break)
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (failure: Exception) {
                val unavailable = failure is ServerError && failure.status in listOf(403, 404)
                error = if (unavailable) "Requests aren’t enabled for this account." else "Couldn’t refresh requests. Try again."
                if (unavailable) requests = emptyList()
                if (requests.isNullOrEmpty()) onRefresh = true
                break
            }
        }
    }
    val all = requests.orEmpty()
    val counts = remember(all) { all.groupingBy { it.filter }.eachCount() }
    val filters = RequestFilter.entries.filter { it == RequestFilter.ALL || it == filter || it in counts }
    val shown = remember(all, filter) { if (filter == RequestFilter.ALL) all else all.filter { it.filter == filter } }
    val chip = if (highlighted in filters) highlighted else filter
    val index = shown.indexOfFirst { it.key == selectedKey }
    val inFilters = index < 0 && !onRefresh
    val focus = remember { FocusRequester() }
    LaunchedEffect(Unit) { focus.requestFocus() }
    LaunchedEffect(chip) { chips.animateScrollToItem((filters.indexOf(chip) - 1).coerceAtLeast(0)) }
    LaunchedEffect(index) {
        if (index >= 0) list.animateScrollToItem((index - 1).coerceAtLeast(0))
        else selectedKey = null
    }
    fun changeFilter(next: RequestFilter) {
        filter = next
        highlighted = next
        selectedKey = null
        onRefresh = false
    }
    fun reload() {
        error = null
        refresh++
    }
    BackHandler(onBack = back)
    Column(Modifier.fillMaxSize().background(Ink).focusRequester(focus).onPreviewKeyEvent {
        val event = it.nativeKeyEvent
        if (event.keyCode == KeyEvent.KEYCODE_BACK) {
            if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) back()
            return@onPreviewKeyEvent true
        }
        if (event.handleSelect {
            when {
                onRefresh -> reload()
                index >= 0 -> open(shown[index].title)
                else -> changeFilter(chip)
            }
        }) return@onPreviewKeyEvent true
        if (event.action != KeyEvent.ACTION_DOWN) return@onPreviewKeyEvent false
        when (event.keyCode) {
            KeyEvent.KEYCODE_DPAD_UP -> when {
                index > 0 -> selectedKey = shown[index - 1].key
                index == 0 -> { selectedKey = null; highlighted = filter }
                else -> onRefresh = true
            }
            KeyEvent.KEYCODE_DPAD_DOWN -> when {
                onRefresh -> onRefresh = false
                index < shown.lastIndex -> selectedKey = shown[index + 1].key
            }
            KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_DPAD_RIGHT -> if (inFilters) {
                val dx = if (event.keyCode == KeyEvent.KEYCODE_DPAD_LEFT) -1 else 1
                highlighted = filters[(filters.indexOf(chip) + dx).coerceIn(filters.indices)]
            }
            else -> return@onPreviewKeyEvent false
        }
        true
    }.focusable().padding(horizontal = Gutter).padding(top = 28.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.weight(1f)) { Heading("My Requests") }
            Control(if (error != null) "Retry" else "Refresh", onRefresh, ::reload)
        }
        LazyRow(state = chips, horizontalArrangement = Arrangement.spacedBy(8.dp),
            contentPadding = PaddingValues(vertical = 17.dp), userScrollEnabled = false) {
            items(filters) { entry ->
                val count = if (entry == RequestFilter.ALL) all.size else counts[entry] ?: 0
                val mark = if (entry == filter) "✓  " else ""
                Control("$mark${entry.label}  $count", inFilters && entry == chip) { changeFilter(entry) }
            }
        }
        val message = error ?: when {
            requests == null -> "Loading requests…"
            all.isEmpty() -> "You haven’t requested anything yet."
            shown.isEmpty() -> "No requests in this filter."
            else -> null
        }
        if (message != null) Text(message, color = Muted, modifier = Modifier.padding(vertical = 12.dp))
        LazyColumn(state = list, userScrollEnabled = false, verticalArrangement = Arrangement.spacedBy(8.dp),
            contentPadding = PaddingValues(bottom = 26.dp)) {
            items(shown, key = { it.key }) { item ->
                RequestRow(item, client, item.key == selectedKey) {
                    selectedKey = item.key
                    onRefresh = false
                    open(item.title)
                }
            }
        }
    }
}

@Composable
private fun RequestRow(request: MyRequest, client: Jellyfin, focused: Boolean, open: () -> Unit) {
    val shape = RoundedCornerShape(13.dp)
    Row(Modifier.fillMaxWidth().clip(shape).background(if (focused) Color(0xff303034) else Color(0xff1b1b1e))
        .border(2.dp, if (focused) Color.White else Color.Transparent, shape)
        .semantics { selected = focused }.clickable(onClick = open).padding(12.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(16.dp)) {
        Box(Modifier.size(108.dp, 61.dp).clip(RoundedCornerShape(7.dp))) { Artwork(client, request.title) }
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(request.title.name, fontSize = 17.sp, color = Color.White, fontWeight = FontWeight.SemiBold,
                maxLines = 1, overflow = TextOverflow.Ellipsis)
            Metadata(request.title, compact = true)
        }
        Column(horizontalAlignment = Alignment.End, verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(request.label, color = Color.White, fontSize = 16.sp, fontWeight = FontWeight.SemiBold)
            if (request.detail.isNotBlank()) Text(request.detail, fontSize = 14.sp, color = Muted)
            if (request.status == "Downloading" && request.percent != null) {
                Box(Modifier.size(175.dp, 4.dp).clip(RoundedCornerShape(2.dp)).background(ActionFill)) {
                    Box(Modifier.fillMaxHeight().fillMaxWidth(request.percent / 100f).background(Accent))
                }
            }
        }
    }
}
