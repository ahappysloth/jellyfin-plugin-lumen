package io.turnal.lumen.tv

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch
import okhttp3.HttpUrl.Companion.toHttpUrl
import org.json.JSONArray
import org.json.JSONObject

internal data class RequestSeason(val number: Int, val name: String, val state: String)
internal data class RequestOffer(
    val type: String, val tmdbId: Int, val state: String, val allowed: Boolean,
    val seasons: List<RequestSeason>, val pending: Boolean = false,
) {
    val available = seasons.filter { it.state == "None" }.map { it.number }.toSet()
    val canRequest = allowed && state !in setOf("Available", "Blocklisted") &&
        (if (type == "tv") available.isNotEmpty() else state == "None")
    val status get() = when {
        pending -> "Awaiting approval"
        state == "PartlyAvailable" -> "Partly available"
        state == "None" -> if (allowed) "Not in your library" else "Requests unavailable"
        else -> state
    }

    fun body(selection: Set<Int>): JSONObject {
        require(canRequest)
        // The server interprets an empty array as ALL seasons, including future ones.
        if (type == "tv") require(selection.isNotEmpty() && available.containsAll(selection))
        return JSONObject().put("MediaType", type).put("TmdbId", tmdbId)
            .put("Seasons", if (type == "tv") JSONArray(selection.sorted()) else JSONObject.NULL)
    }

    fun accepted(selection: Set<Int>, response: JSONObject): RequestOffer {
        val result = response.getString("State")
        return copy(state = when {
            state == "PartlyAvailable" -> state
            result == "None" -> "Requested"
            else -> result
        }, pending = response.optBoolean("NeedsApproval"), seasons = seasons.map {
            if (it.number in selection) it.copy(state = "Requested") else it
        })
    }
}

internal fun JSONObject.requestOffer(): RequestOffer? {
    val type = text("MediaType")
    val id = optInt("TmdbId")
    if (type !in setOf("movie", "tv") || id <= 0) return null
    val seasons = objects("Seasons").filter { it.optInt("Number") > 0 }.map {
        RequestSeason(it.getInt("Number"), it.text("Name").ifBlank { "Season ${it.getInt("Number")}" }, it.text("State"))
    }
    return RequestOffer(type, id, text("State"), optBoolean("CanRequest"), seasons)
}

internal suspend fun Jellyfin.submit(offer: RequestOffer, selection: Set<Int>): RequestOffer =
    offer.accepted(selection, request("Lumen/Requests", offer.body(selection)))

internal suspend fun Jellyfin.searchCatalog(term: String): List<Title> {
    if (term.trim().length !in 1..100 || !requestsEnabled()) return emptyList()
    val url = "$base/Lumen/Requests/Search".toHttpUrl().newBuilder().addQueryParameter("query", term.trim()).build()
    return request(url.toString().removePrefix("$base/")).objects("Results").map { it.catalogTitle() }
        .filter { it.catalogPath != null && (it.id == null || it.kind == "Series") }.distinctBy { it.catalogPath }
}

@Composable
internal fun RequestDialog(title: String, offer: RequestOffer, client: Jellyfin,
                           dismiss: () -> Unit, accepted: (RequestOffer) -> Unit) {
    var selected by remember { mutableStateOf(offer.available) }
    var sending by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }
    val scope = rememberCoroutineScope()
    val tv = offer.type == "tv"
    fun cancel() { if (!sending) dismiss() }
    fun send() {
        if (sending || (tv && selected.isEmpty())) return
        sending = true
        val chosen = selected
        scope.launch {
            try {
                accepted(client.submit(offer, chosen))
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (failure: Exception) {
                error = when ((failure as? ServerError)?.status) {
                    403 -> "Permission or quota prevented this request."
                    409 -> "Already requested or unavailable."
                    else -> "Couldn’t confirm this request. Check its status before trying again."
                }
                sending = false
            }
        }
    }
    Dialog(onDismissRequest = ::cancel) {
        Column(Modifier.widthIn(max = 490.dp).background(Ink, RoundedCornerShape(16.dp)).padding(26.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)) {
            Text("Request $title?", color = Color.White, fontSize = 22.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
            if (tv) {
                Text("Choose seasons", color = Muted)
                LazyColumn(Modifier.heightIn(max = 185.dp), contentPadding = PaddingValues(5.dp),
                    verticalArrangement = Arrangement.spacedBy(7.dp)) {
                    if (offer.available.size > 1) item {
                        val all = selected == offer.available
                        Action(if (all) "Clear selection" else "Select all") {
                            if (!sending) selected = if (all) emptySet() else offer.available
                        }
                    }
                    items(offer.seasons) { season ->
                        val n = season.number
                        if (n !in offer.available) Text("${season.name}  ·  ${season.state}", color = Muted)
                        else Action((if (n in selected) "✓  " else "") + season.name) {
                            if (!sending) selected = if (n in selected) selected - n else selected + n
                        }
                    }
                }
            }
            error?.let { Text(it, color = Color(0xffff9298)) }
            Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                Action("Cancel", first = true, click = ::cancel)
                if (sending) Text("Sending…", color = Color.White)
                else if (!tv || selected.isNotEmpty()) Action("Send request", click = ::send)
                else Text("Select a season", color = Muted)
            }
        }
    }
}
