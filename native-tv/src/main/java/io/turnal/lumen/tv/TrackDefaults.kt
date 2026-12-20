package io.turnal.lumen.tv

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

internal data class TrackDefaults(val audio: String, val subtitles: String, val rememberAudio: Boolean) {
    fun changes(saved: TrackDefaults) = JSONObject().apply {
        if (audio != saved.audio) put("Audio", audio)
        if (subtitles != saved.subtitles) put("Subtitles", subtitles)
        if (rememberAudio != saved.rememberAudio) put("RememberAudio", rememberAudio)
    }

    companion object {
        fun read(data: JSONObject) = TrackDefaults(data.text("Audio"), data.text("Subtitles"),
            data.getBoolean("RememberAudio"))
    }
}

internal suspend fun Jellyfin.readDefaults() =
    fetch("Lumen/Tracks", timeoutSeconds = 3) { TrackDefaults.read(JSONObject(it)) }

private data class Language(val code: String, val name: String, val group: String? = null)

private suspend fun Jellyfin.languages() = fetch("Localization/Cultures") { json ->
    val list = JSONArray(json)
    (0 until list.length()).map { i ->
        val item = list.getJSONObject(i)
        Language(item.text("ThreeLetterISOLanguageName"), item.text("DisplayName"))
    }.filter { it.code.isNotBlank() && it.name.isNotBlank() }.distinctBy { it.code }
        .sortedBy { it.name }.also { require(it.isNotEmpty()) }
}

private enum class Picker(val label: String) { AUDIO("Audio"), SUBTITLES("Subtitles") }

@Composable
internal fun TrackDefaultsPage(client: Jellyfin, back: () -> Unit) {
    var saved by remember(client) { mutableStateOf<TrackDefaults?>(null) }
    var draft by remember(client) { mutableStateOf<TrackDefaults?>(null) }
    var languages by remember { mutableStateOf(emptyList<Language>()) }
    var message by remember { mutableStateOf("") }
    var attempt by remember { mutableIntStateOf(0) }
    var picker by remember { mutableStateOf<Picker?>(null) }
    var lastPicker by remember { mutableStateOf(Picker.AUDIO) }
    var saving by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    LaunchedEffect(client, attempt) {
        message = ""
        try {
            val current = client.readDefaults()
            client.trackDefaults = current
            languages = optionalSection { client.languages() }.orEmpty()
            if (languages.isEmpty()) message = "Language list unavailable. Reopen settings to retry."
            saved = current
            draft = current
        } catch (cancel: CancellationException) { throw cancel }
        catch (error: Exception) {
            message = if ((error as? ServerError)?.status == 404) "Update the Lumen server plugin to use these settings."
                else "Couldn’t load your settings. Try again."
        }
    }

    fun open(field: Picker) {
        if (saving) return
        lastPicker = field
        picker = field
    }
    fun edit(value: TrackDefaults) {
        message = ""
        draft = value
    }
    fun save(value: TrackDefaults) {
        if (saving || saved == value) return
        saving = true
        message = "Saving…"
        scope.launch {
            try {
                client.fetch("Lumen/Tracks", value.changes(requireNotNull(saved))) { Unit }
                client.trackDefaults = value
                saved = value
                message = "Defaults saved for this profile."
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) { message = "Couldn’t save. Check your account permissions and try again." }
            finally { saving = false }
        }
    }

    BackHandler { if (!saving) back() }
    val value = draft
    val active = picker
    val file = Language("default", "File default")
    val jellyfin = Language("default", "Jellyfin default")
    val off = Language("off", "Off")
    fun label(code: String, fallback: Language) = when (code) {
        "default" -> fallback.name
        "off" -> off.name
        else -> languages.find { it.code == code }?.name ?: "Custom (Jellyfin)"
    }
    Welcome {
        if (value != null && active != null) {
            val audio = active == Picker.AUDIO
            LanguageList(active.label, if (audio) value.audio else value.subtitles,
                if (audio) listOf(file) else listOf(off, jellyfin), languages, { picker = null }) { code ->
                edit(if (audio) value.copy(audio = code) else value.copy(subtitles = code))
                picker = null
            }
        } else {
            Heading("Audio and subtitles")
            if (value == null) {
                Text(message.ifBlank { "Loading…" }, color = Muted)
                if (message.isNotEmpty()) Action("Retry", first = true) { attempt++ }
                Action("Back", first = message.isEmpty(), click = back)
            } else {
                Text("Remembered audio can override your language. Off hides subtitles until you choose a track.",
                    Modifier.widthIn(max = 540.dp), color = Muted)
                Action("Audio · " + label(value.audio, file), first = lastPicker == Picker.AUDIO) { open(Picker.AUDIO) }
                Action("Subtitles · " + label(value.subtitles, jellyfin), first = lastPicker == Picker.SUBTITLES) { open(Picker.SUBTITLES) }
                Action("Remember audio choices · " + if (value.rememberAudio) "On" else "Off") {
                    if (!saving) edit(value.copy(rememberAudio = !value.rememberAudio))
                }
                Action("Save defaults") {
                    if (value == saved) message = "These defaults are already saved." else save(value)
                }
                Action("Back") { if (!saving) back() }
                if (message.isNotEmpty()) Text(message, color = Muted)
            }
        }
    }
}

// Jellyfin lists hundreds of languages. Keep the current choice and English close, then browse by initial.
@Composable
private fun LanguageList(label: String, selected: String, defaults: List<Language>, languages: List<Language>,
                         close: () -> Unit, pick: (String) -> Unit) {
    var group by remember { mutableStateOf<String?>(null) }
    val groups = remember(languages) { languages.groupBy { it.name.take(1).uppercase() } }
    fun back() { if (group == null) close() else group = null }
    BackHandler { back() }
    Heading(label)
    val entries = groups[group] ?: (defaults + languages.filter { it.code == selected || it.code == "eng" } +
        groups.keys.map { Language("", it + "…", it) })
    key(group) {
        var initial by remember { mutableStateOf(true) }
        LazyColumn(Modifier.heightIn(max = 300.dp), contentPadding = PaddingValues(10.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)) {
            itemsIndexed(entries) { i, language ->
                val category = language.group != null
                val current = !category && language.code == selected
                Action((if (current) "✓  " else "") + language.name, first = initial && i == 0) {
                    if (category) group = language.group else pick(language.code)
                }
                if (i == 0) LaunchedEffect(Unit) { initial = false }
            }
        }
    }
}
