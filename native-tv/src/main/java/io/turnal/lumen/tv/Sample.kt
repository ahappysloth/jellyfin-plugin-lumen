package io.turnal.lumen.tv

// Offline fixtures use the same lazy lists, focus and detail screens as a connected session.
internal val sample by lazy {
    val names = listOf("Last Light", "Northbound", "Tidal", "Beyond the Pines", "Solaris Ridge",
        "Wild Pacific", "Alpine", "First Snow", "The Crossing", "Nightfall")
    val titles = names.mapIndexed { i, name ->
        Title(name, "Movie", year = (2026 - i % 5).toString(), scene = i, played = i % 3 == 0,
            overview = if (i == 0) "Two climbers race the fading daylight to reach an abandoned observatory high above the clouds."
            else "A journey through remote landscapes, from the last light on the coast to the first snow in the mountains.")
    }
    fun shift(by: Int) = titles.drop(by) + titles.take(by)
    Library(titles.take(4), listOf(
        Shelf("Continue Watching", shift(1).mapIndexed { i, title ->
            title.copy(positionMs = (i * 17L + 42) % 90, durationMs = 100, played = false)
        }),
        Shelf("Top 10 Movies This Week", shift(3), true),
        Shelf("Top 10 Shows This Week", shift(6).map { it.copy(kind = "Series") }, true),
        Shelf("Recently Added", shift(4)),
        Shelf("Popular This Week", shift(7)),
    ), previewDelay = 3)
}

internal val sampleCollections = listOf(Collection("Movies", "Movie"), Collection("TV Shows", "Series"))

internal fun samplePage(collection: Collection?, favorites: Boolean, term: String, sort: Sort = Sort.TITLE, filter: Filter = Filter.ALL): Page {
    val items = sample.shelves.flatMap { it.titles }
        .filter { when (filter) {
            Filter.ALL -> true
            Filter.PLAYED -> it.played
            Filter.UNPLAYED -> !it.played
            Filter.STARTED -> it.positionMs > 0
        } }
        .distinctBy { it.name to it.kind }
        .filter { collection == null || it.kind == collection.kind }
        .filter { !favorites || it.scene in listOf(0, 3, 6) }
        .filter { it.name.contains(term.trim(), ignoreCase = true) }
        .sortedWith(when (sort) {
            Sort.TITLE -> compareBy { it.name }
            Sort.YEAR -> compareByDescending { it.year }
            Sort.NEW -> compareByDescending { it.scene }
        })
    return Page(items, items.size)
}

internal fun demoInfo(title: Title) = TitleInfo(
    title, listOf("Adventure", "Drama"), "PG-13",
    listOf(Person("Mira Lane", "Avery"), Person("Alex Chen", "Sam"), Person("Lena Brooks", "Riley"),
        Person("Jon Parks", "Max"), Person("Ivy James", "Taylor"), Person("Noah Ellis", "Theo"),
        Person("Sara Cruz", "Emery"), Person("Leo Reed", "Quinn")),
    related = sample.shelves.first().titles.filter { it.name != title.name }.map { it.copy(kind = title.kind) },
)
