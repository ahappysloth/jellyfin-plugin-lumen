package io.turnal.lumen.tv

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class LibraryTest {
    @Test fun virtualEpisodesAreSkippedForPlayListsAndAutoplay() {
        val data = JSONObject("""{"Items":[
            {"Id":"1","Type":"Episode","Name":"Missing","IsMissing":true},
            {"Id":"2","Type":"Episode","Name":"Virtual","LocationType":"Virtual"},
            {"Id":"3","Type":"Episode","Name":"Available","ParentIndexNumber":1}]}""")
        assertEquals("3", firstRegularEpisode(data)?.id)
        assertEquals("3", episodes(data).single().id)
        assertEquals("3", titles(data).single().id)
    }

    @Test fun staleLauncherWorkIsInvalidatedEvenAfterReenabling() {
        val generation = LauncherGeneration()
        val queued = generation.current()
        val next = generation.invalidate()
        assertNotEquals(queued, next)
        assertEquals(next, generation.current())
    }

    @Test fun mixedRowsKeepTheirRanksAndUseTheFirstShelfWhenHeroIsEmpty() {
        val data = parseHome(JSONObject("""
            {"Hero":[],"Rows":[
                {"Type":"Empty","Title":"Empty","Items":[]},
                {"Type":"Top10Movies","Title":"Movies","Entries":[
                    {"Catalog":{"Title":"New","MediaType":"movie","JellyfinItemId":null,"Year":null,"Poster":"one.jpg"}},
                    {"Item":{"Id":"two","Name":"Second","Type":"Movie","ImageTags":{"Primary":"tag"}}}
                ]}
            ]}
        """))
        val shelf = data.shelves.single()
        assertTrue(shelf.ranked)
        assertEquals(listOf("New", "Second"), shelf.titles.map { it.name })
        assertEquals(shelf.titles, data.featured)
        assertEquals("", data.featured.first().year)
        assertFalse(data.featured.first().playable)
        assertTrue(data.featured.last().playable)
        assertEquals("Items/two/Images/Primary", data.featured.last().poster)
    }

    @Test fun heroHasPriorityAndEpisodeTicksConvertToMilliseconds() {
        val data = parseHome(JSONObject("""
            {"Hero":[{"Item":{"Name":"Original","Id":"show","Type":"Series"}}],
             "Rows":[{"Title":"Continue Watching","Type":"Resume","Entries":null,"Items":[
                {"Id":"one","Name":"Pilot","Type":"Episode","SeriesName":"Original",
                 "ParentIndexNumber":1,"IndexNumber":2,"ParentBackdropItemId":"show",
                 "RunTimeTicks":36000000000,"UserData":{"PlaybackPositionTicks":24000000000}}
             ]}]}
        """))
        assertTrue(data.featured.single().playable)
        val episode = data.shelves.single().titles.single()
        assertEquals("Original  ·  S1 E2", episode.name)
        assertEquals("Items/show/Images/Backdrop", episode.backdrop)
        assertEquals(2400000L, episode.positionMs)
        assertEquals(3600000L, episode.durationMs)
        assertTrue(episode.playable)
    }

    @Test fun titleLogosUseLocalArtworkThenParentArtworkAndOmitMissingImages() {
        val data = parseHome(JSONObject("""
            {"Rows":[{"Type":"Recent","Title":"Recent","Entries":[
                {"Item":{"Id":"a","Name":"A","Type":"Movie","ImageTags":{"Logo":"tag"},"ParentLogoItemId":"b"}},
                {"Item":{"Id":"c","Name":"C","Type":"Episode","ParentLogoItemId":"b"}},
                {"Item":{"Id":"d","Name":"D","Type":"Movie","ParentLogoItemId":null}},
                {"Catalog":{"Title":"E","MediaType":"movie","Logo":"logo.png"}}
            ]}]}
        """))
        assertEquals(listOf("Items/a/Images/Logo", "Items/b/Images/Logo", null,
            "Lumen/Requests/Image/w300/logo.png"), data.shelves.single().titles.map { it.logo })
    }

    @Test fun emptyAccountHasNoFeaturedItem() {
        assertTrue(parseHome(JSONObject("""{"Hero":null,"Rows":[]}""")).featured.isEmpty())
    }
}
