package io.turnal.lumen.tv

import org.json.JSONObject

internal data class Title(
    val name: String,
    val kind: String,
    val id: String? = null,
    val overview: String = "",
    val year: String = "",
    val poster: String? = null,
    val backdrop: String? = null,
    val positionMs: Long = 0,
    val durationMs: Long = 0,
    val scene: Int = 0,
    val logo: String? = null,
    val played: Boolean = false,
    val favorite: Boolean = false,
    val trailer: Trailer? = null,
    val number: Int = 0,
    val catalogPath: String? = null,
    val seriesId: String? = null,
    val seasonNumber: Int = 0,
    val seriesName: String = "",
    val episodeName: String = "",
) {
    val playable get() = id != null && kind in setOf("Movie", "Episode", "Video", "Trailer", "Series")
}

internal data class Shelf(val name: String, val titles: List<Title>, val ranked: Boolean = false, val continuing: Boolean = false)
internal data class Library(val featured: List<Title>, val shelves: List<Shelf>, val previewDelay: Int? = null, val onlinePreviews: Boolean = false)
internal data class Trailer(val localId: String? = null, val remote: String? = null)
internal enum class Sort(val label: String, val field: String) {
    TITLE("Title A–Z", "SortName"), NEW("Recently added", "DateCreated"), YEAR("Release year", "PremiereDate")
}
internal enum class Filter(val label: String, val value: String?) {
    ALL("All titles", null), UNPLAYED("Unwatched", "IsUnplayed"), STARTED("In progress", "IsResumable"), PLAYED("Watched", "IsPlayed")
}

internal fun JSONObject.text(key: String) = if (isNull(key)) "" else optString(key)
internal fun JSONObject.objects(key: String): List<JSONObject> {
    val array = optJSONArray(key) ?: return emptyList()
    return (0 until array.length()).mapNotNull { array.optJSONObject(it) }
}

internal fun JSONObject.libraryTitle(): Title {
    val id = getString("Id")
    val kind = getString("Type")
    val name = if (kind == "Episode" && text("SeriesName").isNotBlank())
        "${text("SeriesName")}  ·  S${optInt("ParentIndexNumber")} E${optInt("IndexNumber")}"
    else getString("Name")
    val tags = optJSONObject("ImageTags")
    val backdrop = when {
        !optJSONArray("BackdropImageTags")?.optString(0).isNullOrEmpty() -> "Items/$id/Images/Backdrop"
        tags?.has("Thumb") == true -> "Items/$id/Images/Thumb"
        text("ParentBackdropItemId").isNotEmpty() -> "Items/${text("ParentBackdropItemId")}/Images/Backdrop"
        else -> null
    }
    val logo = when {
        tags?.has("Logo") == true -> "Items/$id/Images/Logo"
        text("ParentLogoItemId").isNotEmpty() -> "Items/${text("ParentLogoItemId")}/Images/Logo"
        else -> null
    }
    val poster = if (tags?.has("Primary") == true) "Items/$id/Images/Primary" else null
    return Title(name, kind, id, text("Overview"), text("ProductionYear"), poster, backdrop,
        (optJSONObject("UserData")?.optLong("PlaybackPositionTicks") ?: 0L) / 10_000,
        optLong("RunTimeTicks") / 10_000, logo = logo,
        favorite = optJSONObject("UserData")?.optBoolean("IsFavorite") == true,
        played = optJSONObject("UserData")?.optBoolean("Played") == true, number = optInt("IndexNumber"),
        seriesId = text("SeriesId").ifBlank { null }, seasonNumber = optInt("ParentIndexNumber"),
        seriesName = text("SeriesName"), episodeName = if (kind == "Episode") text("Name") else "")
}

internal fun JSONObject.catalogTitle(): Title {
    fun image(key: String, size: String) = text(key).takeIf { it.isNotBlank() }
        ?.let { "Lumen/Requests/Image/$size/$it" }
    return Title(getString("Title"), if (text("MediaType") == "movie") "Movie" else "Series",
        text("JellyfinItemId").ifBlank { null }, text("Overview"), text("Year"),
        image("Poster", "w300"), image("Backdrop", "w780"), logo = image("Logo", "w300"),
        catalogPath = optInt("TmdbId").takeIf { it > 0 }?.let {
            "Lumen/Requests/Title/${if (text("MediaType") == "movie") "movie" else "tv"}/$it"
        })
}

internal fun remoteTrailer(url: String) = url.takeIf { it.startsWith("https://imdb-video.media-imdb.com/") }
    ?.let { Trailer(remote = it) }

internal fun parseHome(data: JSONObject): Library {
    val rows = data.objects("Rows").mapNotNull { row ->
        // Entries preserves the server's rank order across library and request-only titles.
        val items = if (row.isNull("Entries")) row.objects("Items").map { it.libraryTitle() }
        else row.objects("Entries").mapNotNull {
            it.optJSONObject("Item")?.libraryTitle() ?: it.optJSONObject("Catalog")?.catalogTitle()
        }
        if (items.isEmpty()) null else Shelf(row.getString("Title"), items,
            row.getString("Type") in setOf("Top10Movies", "Top10Shows"), row.text("Type") == "ContinueWatching")
    }
    val hero = data.objects("Hero").map {
        val local = it.text("TrailerItemId")
        val remote = it.text("TrailerImdbUrl").ifBlank { it.text("TrailerImdbUrlHd") }
        val trailer = if (local.isNotBlank()) Trailer(localId = local) else remoteTrailer(remote)
        it.getJSONObject("Item").libraryTitle().copy(trailer = trailer)
    }
    return Library(hero.ifEmpty { rows.firstOrNull()?.titles?.take(5).orEmpty() }, rows)
}

private fun JSONObject.availableItems() = objects("Items").filterNot {
    it.optBoolean("IsMissing") || it.text("LocationType") == "Virtual" || it.optBoolean("IsVirtualItem")
}

internal fun episodes(data: JSONObject) = data.availableItems().map { it.libraryTitle().copy(name = it.getString("Name")) }

internal fun firstRegularEpisode(data: JSONObject): Title? {
    val items = data.availableItems()
    return (items.firstOrNull { it.optInt("ParentIndexNumber") > 0 } ?: items.firstOrNull())?.libraryTitle()
}

internal fun titles(data: JSONObject) = data.availableItems().map { it.libraryTitle() }

internal data class Collection(val label: String, val kind: String, val id: String? = null)
internal data class Page(val items: List<Title>, val total: Int, val received: Int = items.size) {
    // Server offsets include missing and virtual items even though the grid hides them.
    fun nextOffset(start: Int) = (start + received).takeIf { received > 0 && it < total }
}

internal fun browsePage(data: JSONObject) = Page(titles(data), data.getInt("TotalRecordCount"), data.objects("Items").size)

internal fun collections(data: JSONObject) = data.objects("Items").mapNotNull {
    val kind = when (it.text("CollectionType")) {
        "movies" -> "Movie"
        "tvshows" -> "Series"
        else -> return@mapNotNull null
    }
    Collection(it.getString("Name"), kind, it.getString("Id"))
}
