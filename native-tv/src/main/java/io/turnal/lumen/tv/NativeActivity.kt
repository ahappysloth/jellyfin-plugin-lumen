package io.turnal.lumen.tv

import android.content.SharedPreferences
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.tv.material3.darkColorScheme
import androidx.tv.material3.ButtonDefaults
import androidx.tv.material3.ProvideTextStyle
import androidx.compose.ui.text.font.Font
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import androidx.tv.material3.Button
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import java.util.UUID
import kotlinx.coroutines.*

internal val Ink = Color(0xff0f0f0f)
internal val Muted = Color(0xffb3b3b3)
internal val Accent = Color(0xffe30b17)

internal val Inter = FontFamily(
    Font(R.font.inter_400), Font(R.font.inter_500, FontWeight.Medium),
    Font(R.font.inter_600, FontWeight.SemiBold),
)
internal val Gutter = 48.dp
internal val ActionFill = Color(0xb36d6d6e)

class NativeActivity : ComponentActivity() {
    private var launch by mutableStateOf<String?>(null)
    override fun onNewIntent(intent: android.content.Intent) {
        super.onNewIntent(intent)
        launch = resumeKey(intent)
    }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        launch = resumeKey(intent)
        val settings = getSharedPreferences("native", MODE_PRIVATE)
        // A removed last profile can leave setup with no Jellyfin client to retry launcher cleanup.
        if (getSharedPreferences("launcher", MODE_PRIVATE).contains("cleanup")) {
            WatchNext(applicationContext, settings, null)
        }
        setContent {
            MaterialTheme(colorScheme = darkColorScheme()) {
                ProvideTextStyle(TextStyle(fontFamily = Inter, color = Color.White)) {
                    Box(Modifier.fillMaxSize().background(Ink)) { Lumen(settings, launch) { launch = null; intent.data = null } }
                }
            }
        }
    }
}

private enum class Screen { SETUP, CONNECT, LOAD, HOME, SAMPLE, PICKER }

@Composable
private fun Lumen(settings: SharedPreferences, launch: String?, consume: () -> Unit) {
    val profiles = remember { Profiles(settings) }
    var current by remember { mutableStateOf(profiles.active) }
    var device by remember { mutableStateOf(current?.device ?: UUID.randomUUID().toString()) }
    var address by remember { mutableStateOf(profiles.address) }
    var token by remember { mutableStateOf(current?.let(profiles::token)) }
    var page by remember { mutableStateOf(when {
        token != null -> Screen.LOAD
        profiles.saved.isNotEmpty() -> Screen.PICKER
        else -> Screen.SETUP
    }) }
    var error by remember { mutableStateOf("") }
    var attempt by remember { mutableIntStateOf(0) }
    var covered by remember { mutableStateOf(true) }
    var library by remember { mutableStateOf<Library?>(null) }
    val client = remember(address, token, device) { if (address.isBlank()) null else Jellyfin(address, device, token) }
    val context = androidx.compose.ui.platform.LocalContext.current.applicationContext
    val preferences = remember(device) { context.getSharedPreferences("tv-$device", 0) }
    val watch = remember(device, client) { client?.let { WatchNext(context, preferences, it) } }

    val lifecycle by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    LaunchedEffect(client, lifecycle, token) {
        if (client != null && token != null && lifecycle == Lifecycle.State.RESUMED) {
            client.playbackDefaults(refresh = true)
        }
    }

    fun select(profile: Profile?) {
        error = ""
        if (profile != current) watch?.clear()
        if (profile != null) {
            profiles.select(profile)
            current = profile
        }
        consume()
        library = null
        device = profile?.device ?: UUID.randomUUID().toString()
        address = profile?.address ?: profiles.address
        token = profile?.let(profiles::token)
        page = if (profile == null) Screen.SETUP else Screen.LOAD
    }
    fun forget() {
        if (token != null) client?.logout()
        current?.let(profiles::remove)
        watch?.clear()
        preferences.edit().clear().apply()
        current = null
        val message = error
        select(null)
        error = message
        if (profiles.saved.isNotEmpty()) page = Screen.PICKER
    }
    when (page) {
        Screen.PICKER -> ProfilePicker(profiles.saved, current, { select(current) }, ::select)
        Screen.SETUP -> {
            BackHandler(enabled = profiles.saved.isNotEmpty()) { page = Screen.PICKER }
            Setup(address, error, demo = { page = Screen.SAMPLE }) { input ->
                val url = runCatching { baseAddress(input) }.getOrNull()
                if (url == null) error = "Use HTTPS or a private LAN address such as http://192.168.1.10:8096."
                else {
                    error = ""
                    address = url
                    page = Screen.CONNECT
                }
            }
        }
        Screen.CONNECT, Screen.LOAD -> {
            var code by remember { mutableStateOf("") }
            var removing by remember(page) { mutableStateOf(false) }
            BackHandler {
                if (removing) {
                    removing = false
                    return@BackHandler
                }
                error = ""
                page = if (page == Screen.CONNECT) Screen.SETUP else Screen.PICKER
            }
            LaunchedEffect(page, attempt) {
                try {
                    if (page == Screen.CONNECT) {
                        val key = client!!.signIn { code = it }
                        val session = Jellyfin(address, device, key)
                        val profile = try {
                            ensureActive()
                            val me = session.request("Users/Me")
                            ensureActive()
                            val id = me.getString("Id")
                            val known = profiles.saved.find { it.address == address && it.user == id }
                            // Quick Connect issued the token for this device, even for an existing user.
                            val profile = Profile(device, address, me.getString("Name"), id)
                            known?.let { old ->
                                profiles.token(old)?.let { Jellyfin(old.address, old.device, it).logout() }
                                context.getSharedPreferences("tv-${old.device}", 0).edit().clear().apply()
                            }
                            profiles.save(profile, key, replacing = known)
                            profile
                        } catch (failure: Exception) {
                            session.logout()
                            throw failure
                        }
                        current = profile
                        token = key
                        page = Screen.LOAD
                    } else {
                        val data = client!!.home()
                        if (data.featured.isEmpty()) error = "No titles are available for this account."
                        else {
                            library = data
                            page = Screen.HOME
                        }
                    }
                } catch (cancel: CancellationException) {
                    throw cancel
                } catch (failure: Exception) {
                    error = when {
                        page == Screen.CONNECT -> "Couldn’t connect. Check the address and Quick Connect, then try again."
                        failure is ServerError && failure.status == 404 -> "Enable the Lumen plugin on this Jellyfin server."
                        else -> "Couldn’t load Home. Check your connection or sign in again."
                    }
                    if (page == Screen.CONNECT) page = Screen.SETUP
                    else if ((failure as? ServerError)?.status == 401) forget()
                }
            }
            Welcome {
                if (removing) {
                    Heading("Disconnect this profile?")
                    Text("Remove the saved sign-in for ${current?.name} from this TV.", color = Muted)
                    Action("Cancel", first = true) { removing = false }
                    Action("Disconnect") { error = ""; forget() }
                } else if (error.isNotBlank()) {
                    Text(error, color = Color.White)
                    Action("Retry", first = true) { error = ""; attempt++ }
                    Action("Switch profile") { page = Screen.PICKER }
                    if (current != null) Action("Disconnect") { removing = true }
                } else if (page == Screen.CONNECT && code.isNotEmpty()) {
                    Heading("Quick Connect")
                    Text(code, color = Color.White, fontSize = 48.sp, letterSpacing = 8.sp)
                    Text("Open Quick Connect on your signed-in device and approve this code.", color = Muted)
                } else Heading(if (page == Screen.CONNECT) "Connecting…" else "Loading your library…")
                Text(if (page == Screen.CONNECT) "Back to change server" else "Back to switch profiles", color = Muted, fontSize = 13.sp)
            }
        }
        Screen.SAMPLE -> Home(sample, null) { page = Screen.SETUP }
        Screen.HOME -> key(device) {
            val profile = requireNotNull(current)
            LaunchedEffect(profile) {
                if (profile.user.isBlank()) {
                    val me = optionalSection { client!!.request("Users/Me") } ?: return@LaunchedEffect
                    val updated = profile.copy(name = me.getString("Name"), user = me.getString("Id"))
                    profiles.save(updated, requireNotNull(token))
                    current = updated
                }
            }
            CompositionLocalProvider(LocalProfiles provides ProfileMenu(profile, profiles.saved, ::select),
                LocalProfileSettings provides preferences, LocalWatchNext provides watch,
                LocalRevealingHome provides covered) {
                Home(library!!, client, launch, consume) { forget() }
            }
        }
    }
    if (covered) StartupVeil(ready = page != Screen.LOAD || error.isNotEmpty()) { covered = false }
}

@Composable
private fun Setup(initial: String, error: String, demo: () -> Unit, connect: (String) -> Unit) {
    val connectFocus = remember { FocusRequester() }
    var input by remember { mutableStateOf(initial) }
    var fieldFocused by remember { mutableStateOf(false) }
    var searching by remember { mutableStateOf(true) }
    val servers = remember { mutableStateMapOf<String, String>() }
    LaunchedEffect(Unit) {
        val discovery = Discovery()
        try {
            withContext(Dispatchers.IO) {
                discovery.search { name, url ->
                    launch(Dispatchers.Main) { servers[url] = name }
                }
            }
            searching = false
        } finally { discovery.cancel() }
    }
    Welcome {
        Heading("Connect to Jellyfin")
        Text(if (searching) "Looking for nearby servers…" else "Select a server or enter its address.", color = Muted)
        servers.entries.take(2).forEach { (url, name) ->
            Action("$name    $url") { connect(url) }
        }
        val shape = RoundedCornerShape(12.dp)
        BasicTextField(
            value = input, onValueChange = { input = it }, singleLine = true,
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Next),
            keyboardActions = KeyboardActions(onNext = { connectFocus.requestFocus() }),
            textStyle = TextStyle(fontFamily = Inter, color = Color.White, fontSize = 17.sp),
            cursorBrush = SolidColor(Accent),
            modifier = Modifier.width(470.dp).onPreviewKeyEvent {
                if (it.nativeKeyEvent.keyCode != android.view.KeyEvent.KEYCODE_DPAD_DOWN) false
                else {
                    if (it.nativeKeyEvent.action == android.view.KeyEvent.ACTION_DOWN) connectFocus.requestFocus()
                    true
                }
            }.onFocusChanged { fieldFocused = it.isFocused }
                .background(Color.White.copy(alpha = .08f), shape)
                .border(2.dp, if (fieldFocused) Accent else Color.Transparent, shape).padding(15.dp),
            decorationBox = { edit ->
                Box {
                    if (input.isEmpty()) Text("Server address", color = Muted)
                    edit()
                }
            },
        )
        if (error.isNotEmpty()) Text(error, color = Color(0xffff9298))
        Row(horizontalArrangement = Arrangement.spacedBy(18.dp)) {
            Action("Quick Connect", first = true, requester = connectFocus) { connect(input) }
            Action("Explore demo", click = demo)
        }
    }
}

@Composable
internal fun Welcome(content: @Composable ColumnScope.() -> Unit) {
    Box(Modifier.fillMaxSize()) {
        Landscape(0)
        Scrim()
        Column(Modifier.align(Alignment.CenterStart).padding(start = Gutter),
            verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Brand()
            content()
        }
    }
}

@Composable
internal fun Heading(value: String) {
    Text(value, color = Color.White, fontSize = 31.sp, fontWeight = FontWeight.SemiBold, maxLines = 2)
}

@Composable
internal fun Action(label: String, first: Boolean = false, requester: FocusRequester? = null, icon: Int? = null, click: () -> Unit) {
    val focus = requester ?: remember { FocusRequester() }
    Button(onClick = click, modifier = Modifier.focusRequester(focus),
        shape = ButtonDefaults.shape(shape = RoundedCornerShape(8.dp)),
        colors = ButtonDefaults.colors(containerColor = ActionFill, contentColor = Color.White,
            focusedContainerColor = Color.White, focusedContentColor = Ink)) {
        if (icon != null) {
            Glyph(icon, androidx.tv.material3.LocalContentColor.current)
            Spacer(Modifier.width(8.dp))
        }
        Text(label, color = androidx.tv.material3.LocalContentColor.current, fontFamily = Inter, fontSize = 15.sp, fontWeight = FontWeight.SemiBold,
            maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
    LaunchedEffect(first) { if (first) focus.requestFocus() }
}
