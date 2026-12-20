package io.turnal.lumen.tv

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class PlayerLayoutTest {
    private val english = Track(1, "English - AAC - 5.1", language = "eng")
    private val spanish = Track(2, "Spanish - Stereo", language = "spa")
    private val captions = Track(3, "English - SUBRIP - External", true, "eng")
    private val translated = Track(4, "Spanish - External", true, "spa")
    private val stream = Stream("", "item", "source", "session", false, listOf(english, spanish),
        listOf(translated, captions), 1, null, null)

    @Test fun headerKeepsSeriesAndEpisodeNamesSeparateBeforeMetadataArrives() {
        val episode = JSONObject("""{"Type":"Episode","Id":"a","Name":"The Pilot","IndexNumber":2,
            "ParentIndexNumber":1,"SeriesName":"The Show"}""").libraryTitle()
        assertEquals(PlayerHeading("The Show", "S1: E2  “The Pilot”"), playerHeading(episode, null))
        assertEquals(PlayerHeading("The Show", "S1: E2  “The Pilot”"), playerHeading(episode.copy(name = "The Pilot"), null))
        assertEquals(PlayerHeading("The Show", "S1: E2  “New title”"),
            playerHeading(episode, JSONObject().put("Name", "New title")))
        assertEquals(PlayerHeading("Atlas"), playerHeading(Title("Atlas", "Movie"), null))
    }

    @Test fun languageShortcutPrefersMatchingLanguageAndPreservesQualityAndAudio() {
        val options = Options(quality = Quality.COMPATIBILITY, audio = 1)
        val choices = languageChips(stream, options)
        assertEquals(listOf("English", "English with subtitles", "Other…"), choices.map { it.label })
        assertSame(choices.first(), choices.single { it.active })
        assertEquals(options.copy(sub = captions), choices[1].choice)
        assertNull(choices.last().choice)
    }

    @Test fun selectedForeignSubtitlesAreNamedAndCanBeTurnedOff() {
        val options = Options(sub = translated)
        val choices = languageChips(stream, options)
        assertEquals("English with Spanish subtitles", choices.single { it.active }.label)
        assertEquals(options.copy(sub = null), choices.first().choice)
    }

    @Test fun noGuessingLanguagesWhenOnlyTheCodecIsKnown() {
        val untagged = stream.copy(audio = listOf(Track(1, "OPUS")), subtitles = listOf(captions))
        assertEquals(listOf("Subtitles off", "English subtitles", "Other…"),
            languageChips(untagged, Options()).map { it.label })
        assertTrue(languageChips(null, Options()).isEmpty())
        assertTrue(languageChips(stream.copy(audio = emptyList(), subtitles = emptyList()), Options()).isEmpty())
    }

    @Test fun secondAudioLanguageIsAvailableWhenThereAreNoCaptions() {
        val choices = languageChips(stream.copy(subtitles = emptyList()), Options())
        assertEquals("Spanish", choices[1].label)
        assertEquals(2, choices[1].choice?.audio)
    }

    @Test fun arrowNavigationStaysOnVisibleControls() {
        val play = PlayerRow.TRANSPORT
        assertEquals(PlayerRow.HEADER, play.move(false, true))
        assertEquals(PlayerRow.LANGUAGES, play.move(true, true))
        assertEquals(play, play.move(true, false))
        assertEquals(play, PlayerRow.HEADER.move(true, true))
        assertEquals(play, PlayerRow.LANGUAGES.move(false, true))
    }
}
