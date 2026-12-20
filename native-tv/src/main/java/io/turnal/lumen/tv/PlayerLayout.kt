package io.turnal.lumen.tv

import org.json.JSONObject

internal data class PlayerHeading(val title: String, val episode: String = "")

internal fun playerHeading(item: Title, metadata: JSONObject?): PlayerHeading {
    if (item.kind != "Episode") return PlayerHeading(item.name)
    val series = metadata?.text("SeriesName").orEmpty().ifBlank { item.seriesName }
    val name = metadata?.text("Name").orEmpty().ifBlank { item.episodeName }
    val season = metadata?.optInt("ParentIndexNumber", item.seasonNumber) ?: item.seasonNumber
    val number = metadata?.optInt("IndexNumber", item.number) ?: item.number
    val episode = buildList {
        if (number > 0) add("S$season: E$number")
        if (series.isNotBlank() && name.isNotBlank()) add("“$name”")
    }
    return PlayerHeading(series.ifBlank { name.ifBlank { item.name } }, episode.joinToString("  "))
}

internal data class LanguageChip(val label: String, val choice: Options?, val active: Boolean = false)

// Jellyfin's DisplayTitle starts with the language, followed by codec, channels and source.
internal fun Track.shortName(): String = label.substringBefore(" - ").trim().ifBlank { language.ifBlank { "Track $index" } }

internal fun languageChips(stream: Stream?, options: Options): List<LanguageChip> {
    if (stream == null || stream.audio.isEmpty() && stream.subtitles.isEmpty()) return emptyList()
    val audio = stream.audio.firstOrNull { it.index == stream.audioIndex }
    val name = audio?.takeIf { it.language.isNotBlank() }?.shortName()
    val sub = options.sub ?: stream.subtitles.firstOrNull {
        !it.forced && audio != null && it.language.isNotBlank() && it.language == audio.language
    } ?: stream.subtitles.firstOrNull { !it.forced } ?: stream.subtitles.firstOrNull()
    return buildList {
        val plain = name ?: if (sub != null) "Subtitles off" else "Default audio"
        add(LanguageChip(plain, options.copy(sub = null), options.sub == null))
        if (sub != null) {
            val same = audio != null && sub.language.isNotBlank() && sub.language == audio.language
            val captions = when {
                name == null -> "${sub.shortName()} subtitles"
                same -> "$name with subtitles"
                else -> "$name with ${sub.shortName()} subtitles"
            }
            val suffix = when { sub.forced -> " (forced)"; sub.sdh -> " (SDH)"; else -> "" }
            add(LanguageChip(captions + suffix, options.copy(sub = sub), options.sub != null))
        } else {
            stream.audio.firstOrNull { it.index != stream.audioIndex && it.language.isNotBlank() && it.shortName() != name }?.let {
                add(LanguageChip(it.shortName(), options.copy(audio = it.index)))
            }
        }
        add(LanguageChip("Other…", null))
    }
}

internal enum class PlayerRow { HEADER, TRANSPORT, LANGUAGES }

internal fun PlayerRow.move(down: Boolean, hasLanguages: Boolean): PlayerRow = when (this) {
    PlayerRow.HEADER -> if (down) PlayerRow.TRANSPORT else this
    PlayerRow.TRANSPORT -> if (!down) PlayerRow.HEADER else if (hasLanguages) PlayerRow.LANGUAGES else this
    PlayerRow.LANGUAGES -> if (down) this else PlayerRow.TRANSPORT
}
