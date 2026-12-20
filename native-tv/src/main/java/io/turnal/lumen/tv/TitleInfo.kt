package io.turnal.lumen.tv

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject

internal data class Person(val name: String, val role: String, val photo: String? = null, val id: String? = null)
internal data class TitleInfo(
    val title: Title,
    val genres: List<String> = emptyList(),
    val rating: String = "",
    val cast: List<Person> = emptyList(),
    val localTrailers: Int = 0,
    val related: List<Title> = emptyList(),
    val seriesId: String? = null,
    val director: String = "",
    val request: RequestOffer? = null,
    val born: String = "",
    val died: String = "",
    val birthplace: String = "",
)

private fun JSONObject.names(key: String): List<String> {
    val values = optJSONArray(key) ?: return emptyList()
    return (0 until values.length()).map { values.optString(it) }.filter { it.isNotBlank() }
}

internal fun JSONObject.titleInfo(original: Title): TitleInfo {
    if (original.id == null) {
        val cast = objects("Cast").map {
            val photo = it.text("Photo").takeIf(String::isNotBlank)?.let { file -> "Lumen/Requests/Image/w185/$file" }
            Person(it.text("Name"), it.text("Character"), photo)
        }
        return TitleInfo(catalogTitle().copy(durationMs = optLong("Runtime") * 60_000),
            names("GenreNames"), cast = cast.take(15), request = requestOffer(), related = objects("Recommendations")
                .map { it.catalogTitle() }.filter { it.catalogPath != original.catalogPath }.take(12))
    }
    val people = objects("People")
    val cast = people.filter { it.text("Type") in listOf("Actor", "GuestStar") }
        .distinctBy { it.text("Id").ifBlank { it.text("Name") } }.take(15).map {
            val id = it.text("Id")
            val photo = if (id.isNotEmpty() && it.text("PrimaryImageTag").isNotEmpty()) "Items/$id/Images/Primary" else null
            Person(it.text("Name"), it.text("Role"), photo, id.ifEmpty { null })
        }
    val full = libraryTitle()
    return TitleInfo(full.copy(overview = full.overview.ifBlank { original.overview },
        poster = full.poster ?: original.poster, backdrop = full.backdrop ?: original.backdrop,
        logo = full.logo ?: original.logo, trailer = original.trailer),
        names("Genres"), text("OfficialRating"), cast, optInt("LocalTrailerCount"),
        seriesId = text("SeriesId").takeIf { full.kind == "Episode" && it.isNotBlank() },
        director = people.firstOrNull { it.text("Type") == "Director" }?.text("Name").orEmpty(),
        born = if (full.kind == "Person") personDate(text("PremiereDate")) else "",
        died = if (full.kind == "Person") personDate(text("EndDate")) else "",
        birthplace = if (full.kind == "Person") names("ProductionLocations").firstOrNull().orEmpty() else "")
}

// Each optional section can fail independently. Never let it block the Play button.
internal suspend fun <T> optionalSection(load: suspend () -> T): T? = try {
    withContext(Dispatchers.IO) { load() }
} catch (cancel: CancellationException) {
    throw cancel
} catch (_: Exception) { null }

internal suspend fun Jellyfin.info(title: Title): TitleInfo {
    val path = title.id?.let { "Items/$it" } ?: title.catalogPath ?: return TitleInfo(title)
    awaitStops()
    val response = request(path)
    val info = response.titleInfo(title)
    if (response.optJSONObject("UserData") != null) reconcile(info.title)
    val seriesId = info.seriesId ?: return info
    val series = optionalSection { request("Items/$seriesId").titleInfo(Title("", "Series", seriesId)) }
        ?: return info
    return info.copy(cast = (info.cast + series.cast).distinctBy { it.name }.take(15),
        genres = info.genres.ifEmpty { series.genres }, rating = info.rating.ifBlank { series.rating },
        localTrailers = series.localTrailers)
}

internal suspend fun Jellyfin.related(id: String) =
    titles(request("Items/$id/Similar?limit=12&fields=Overview"))
        .filter { it.id != id && it.kind in listOf("Movie", "Series") }.distinctBy { it.id }

internal suspend fun Jellyfin.preview(info: TitleInfo, library: Library, manual: Boolean = false): Trailer? {
    if (!manual && library.previewDelay == null) return null
    val title = info.title
    title.trailer?.localId?.let { return title.trailer }
    val id = info.seriesId ?: title.id
    if (id != null && info.localTrailers > 0) {
        val trailers = fetch("Items/$id/LocalTrailers") { JSONArray(it) }
        val local = trailers.optJSONObject(0)?.text("Id")
        if (!local.isNullOrBlank()) return Trailer(localId = local)
    }
    if (!library.onlinePreviews) return null
    title.trailer?.let { return it }
    val path = id?.let { "Lumen/Items/$it" } ?: title.catalogPath ?: return null
    val online = request("$path/Trailer")
    return remoteTrailer(online.text("ImdbUrl").ifBlank { online.text("ImdbUrlHd") })
}
