package io.turnal.lumen.tv

import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import org.json.JSONObject

// Library narrowing, matching the desktop client's genre picker plus the server's year and parental-rating facets.
internal data class Facets(val genres: List<String> = emptyList(), val decades: List<Int> = emptyList(),
                           val ratings: List<String> = emptyList(), val years: List<Int> = emptyList())

internal data class Narrow(val genre: String? = null, val decade: Int? = null, val rating: String? = null, val year: Int? = null)

internal fun facets(data: JSONObject): Facets {
    fun strings(key: String): List<String> {
        val values = data.optJSONArray(key) ?: return emptyList()
        return (0 until values.length()).map { values.optString(it).trim() }.filter { it.isNotEmpty() }.distinct()
    }
    val years = data.optJSONArray("Years")
    val releases = (0 until (years?.length() ?: 0)).map { years!!.optInt(it) }.filter { it > 1800 }
        .distinct().sortedDescending()
    val decades = releases.map { it / 10 * 10 }.distinct()
    return Facets(strings("Genres").sortedWith(String.CASE_INSENSITIVE_ORDER), decades, strings("OfficialRatings"), releases)
}

internal fun decadeLabel(decade: Int) = "${decade}s"
internal fun decadeYears(decade: Int) = (decade until decade + 10).joinToString(",")

internal fun HttpUrl.Builder.narrow(narrow: Narrow) = apply {
    narrow.genre?.let { addQueryParameter("genres", it) }
    (narrow.year?.toString() ?: narrow.decade?.let(::decadeYears))?.let { addQueryParameter("years", it) }
    narrow.rating?.let { addQueryParameter("officialRatings", it) }
}

internal suspend fun Jellyfin.facets(collection: Collection?): Facets {
    val url = "$base/Items/Filters".toHttpUrl().newBuilder()
        .addQueryParameter("includeItemTypes", collection?.kind ?: "Movie,Series")
    collection?.id?.let { url.addQueryParameter("parentId", it) }
    return facets(request(url.build().toString().removePrefix("$base/")))
}

// The demo has no genres or ratings, so only its years narrow the sample grid.
internal fun sampleFacets() = Facets(decades = sample.shelves.flatMap { it.titles }
    .mapNotNull { it.year.toIntOrNull() }.map { it / 10 * 10 }.distinct().sortedDescending())

internal fun Page.narrowed(narrow: Narrow): Page {
    val decade = narrow.decade ?: return this
    val kept = items.filter { (it.year.toIntOrNull() ?: 0) / 10 * 10 == decade }
    return Page(kept, kept.size)
}

private fun Jellyfin.itemsPath(configure: HttpUrl.Builder.() -> Unit): String {
    val url = "$base/Items".toHttpUrl().newBuilder()
        .addQueryParameter("recursive", "true")
        .addQueryParameter("fields", "Overview")
        .addQueryParameter("enableUserData", "true")
    url.configure()
    return url.build().toString().removePrefix("$base/")
}

// A person's page and a collection's page list every title on one page, like the desktop client's grids.
private const val PageTitles = 200

internal suspend fun Jellyfin.personTitles(id: String) = titles(request(itemsPath {
    addQueryParameter("personIds", id)
    addQueryParameter("includeItemTypes", "Movie,Series")
    addQueryParameter("sortBy", "PremiereDate,ProductionYear,SortName")
    addQueryParameter("sortOrder", "Descending")
    addQueryParameter("limit", PageTitles.toString())
}))

internal suspend fun Jellyfin.collectionTitles(id: String, genre: Boolean = false) = titles(request(itemsPath {
    addQueryParameter(if (genre) "genreIds" else "parentId", id)
    addQueryParameter("includeItemTypes", "Movie,Series")
    addQueryParameter("sortBy", "ProductionYear,PremiereDate,SortName")
    addQueryParameter("sortOrder", "Ascending")
    addQueryParameter("limit", PageTitles.toString())
}))

internal fun Person.asTitle() = id?.let { Title(name, "Person", it, poster = photo) }

// Person facts: Jellyfin keeps birth and death as date-only values at UTC midnight.
internal fun personDate(value: String, locale: Locale = Locale.getDefault()): String {
    if (value.isBlank()) return ""
    val date = runCatching { OffsetDateTime.parse(value).withOffsetSameInstant(ZoneOffset.UTC).toLocalDate() }
        .recoverCatching { LocalDate.parse(value.take(10)) }.getOrNull() ?: return ""
    return date.format(DateTimeFormatter.ofPattern("MMMM d, yyyy", locale))
}

internal fun personFacts(info: TitleInfo) = listOfNotNull(
    info.born.takeIf { it.isNotBlank() }?.let { "Born $it" + (info.birthplace.takeIf(String::isNotBlank)?.let { " in $it" } ?: "") },
    info.died.takeIf { it.isNotBlank() }?.let { "Died $it" },
)

internal enum class SearchStyle { POSTER, LANDSCAPE, PERSON }
internal data class SearchSection(val name: String, val titles: List<Title>, val style: SearchStyle)

private const val PerKind = 24

// Searches each kind separately so every section gets its own best matches, like the desktop client.
internal suspend fun Jellyfin.search(term: String): List<SearchSection> = coroutineScope {
    val query = term.trim()
    fun kind(type: String) = async {
        optionalSection {
            titles(request(itemsPath {
                addQueryParameter("includeItemTypes", type)
                addQueryParameter("searchTerm", query)
                addQueryParameter("sortBy", "SortName")
                addQueryParameter("sortOrder", "Ascending")
                addQueryParameter("limit", PerKind.toString())
                addQueryParameter("enableTotalRecordCount", "false")
            }))
        }
    }
    val people = async {
        optionalSection {
            val url = "$base/Persons".toHttpUrl().newBuilder().addQueryParameter("searchTerm", query)
                .addQueryParameter("limit", PerKind.toString()).build().toString().removePrefix("$base/")
            titles(request(url))
        }
    }
    val movies = kind("Movie")
    val shows = kind("Series")
    val episodes = kind("Episode")
    val catalog = async { optionalSection { searchCatalog(query) } }
    val local = listOf(movies.await(), shows.await(), episodes.await(), people.await())
    if (local.all { it == null }) throw IOException()
    searchSections(local[0].orEmpty(), local[1].orEmpty(), local[2].orEmpty(), local[3].orEmpty(), catalog.await().orEmpty())
}

internal fun searchSections(movies: List<Title>, shows: List<Title>, episodes: List<Title>,
                            people: List<Title>, catalog: List<Title>): List<SearchSection> {
    fun Title.key() = id?.replace("-", "")?.lowercase()
    val listed = (movies + shows).mapNotNull { it.key() }.toSet()
    val offers = catalog.filter { it.key() != null && it.catalogPath != null }.associateBy { it.key() }
    val linked = shows.map { show ->
        val path = offers[show.key()]?.catalogPath
        if (path == null) show else show.copy(catalogPath = path)
    }
    return listOf(
        SearchSection("Movies", movies, SearchStyle.POSTER),
        SearchSection("Shows", linked, SearchStyle.POSTER),
        SearchSection("Episodes", episodes, SearchStyle.LANDSCAPE),
        SearchSection("People", people.filter { it.id != null }, SearchStyle.PERSON),
        SearchSection("More to request", catalog.filter { it.key() !in listed }, SearchStyle.POSTER),
    ).filter { it.titles.isNotEmpty() }
}

internal fun sampleSearch(term: String): List<SearchSection> {
    val found = samplePage(null, false, term).items
    return searchSections(found.filter { it.kind == "Movie" }, found.filter { it.kind == "Series" },
        emptyList(), emptyList(), emptyList())
}

internal data class Played(val title: Title, val at: Instant, val seriesId: String? = null, val seriesName: String = "")
internal data class HistoryPage(val played: List<Played>, val more: Boolean)
internal data class HistoryEntry(val key: String, val card: Title, val target: Title)
internal data class HistoryDay(val label: String, val entries: List<HistoryEntry>)

internal fun playedAt(value: String): Instant? = runCatching { Instant.parse(value) }
    .recoverCatching { OffsetDateTime.parse(value).toInstant() }
    .recoverCatching { java.time.LocalDateTime.parse(value).toInstant(ZoneOffset.UTC) }.getOrNull()

// Sorted by last played, titles never played come last: the history stops at the first of them.
internal fun historyPage(data: JSONObject, limit: Int): HistoryPage {
    val items = data.objects("Items")
    val played = items.asSequence().map { item ->
        val at = item.optJSONObject("UserData")?.text("LastPlayedDate")?.let(::playedAt) ?: return@map null
        Played(item.libraryTitle(), at, item.text("SeriesId").ifBlank { null }, item.text("SeriesName"))
    }.takeWhile { it != null }.filterNotNull().toList()
    return HistoryPage(played, played.size == items.size && items.size >= limit)
}

internal const val HistoryLimit = 48

internal suspend fun Jellyfin.history(start: Int, limit: Int = HistoryLimit) = historyPage(request(itemsPath {
    addQueryParameter("includeItemTypes", "Movie,Episode")
    addQueryParameter("sortBy", "DatePlayed")
    addQueryParameter("sortOrder", "Descending")
    addQueryParameter("startIndex", start.toString())
    addQueryParameter("limit", limit.toString())
    addQueryParameter("enableTotalRecordCount", "false")
}), limit)

internal fun playedDay(date: LocalDate, today: LocalDate, locale: Locale = Locale.getDefault()) = when (date) {
    today -> "Today"
    today.minusDays(1) -> "Yesterday"
    else -> date.format(DateTimeFormatter.ofPattern(if (date.year == today.year) "EEE, MMM d" else "EEE, MMM d, yyyy", locale))
}

/**
 * Days newest first. Within a day, a run of episodes of one show (marking a show watched dates every episode the same)
 * is one card that opens the show, like the desktop client's history.
 */
internal fun historyDays(played: List<Played>, zone: ZoneId = ZoneId.systemDefault(),
                         today: LocalDate = LocalDate.now(zone), locale: Locale = Locale.getDefault()): List<HistoryDay> {
    val days = linkedMapOf<LocalDate, MutableList<Played>>()
    played.forEach { days.getOrPut(it.at.atZone(zone).toLocalDate()) { mutableListOf() }.add(it) }
    return days.map { (date, items) ->
        val entries = mutableListOf<HistoryEntry>()
        var i = 0
        while (i < items.size) {
            val item = items[i]
            var end = i + 1
            if (item.title.kind == "Episode" && item.seriesId != null)
                while (end < items.size && items[end].title.kind == "Episode" && items[end].seriesId == item.seriesId) end++
            val count = end - i
            val id = item.title.id.orEmpty()
            entries += if (count == 1) HistoryEntry(id, item.title, item.title)
            else {
                val show = item.seriesName.ifBlank { item.title.name.substringBefore("  ·  ") }
                HistoryEntry("${item.seriesId}/$id", Title("$show  ·  $count episodes", "Series", item.seriesId,
                    backdrop = item.title.backdrop, poster = item.title.poster),
                    Title(show, "Series", item.seriesId))
            }
            i = end
        }
        HistoryDay(playedDay(date, today, locale), entries)
    }
}
