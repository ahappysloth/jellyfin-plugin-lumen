package io.turnal.lumen.tv

import org.junit.Assert.*
import org.junit.Test

class HomeRowsTest {
    @Test fun smoothFrameBudgetTracksTheDisplayRefreshRate() {
        assertEquals(25_000_000L, smoothFrameLimitNanos(60f))
        assertEquals(50_000_000L, smoothFrameLimitNanos(30f))
        assertEquals(62_500_000L, smoothFrameLimitNanos(24f))
    }

    @Test fun initialWatchNextSyncLeavesTheActiveMovieOrSeriesAlone() {
        val movie = Title("Movie", "Movie", "movie")
        val episode = Title("Episode", "Episode", "first", seriesId = "show")
        assertTrue(movie.canSeedWatchNext(null))
        assertTrue(episode.canSeedWatchNext(movie))
        assertFalse(movie.canSeedWatchNext(movie.copy(positionMs = 40_000)))
        assertFalse(episode.canSeedWatchNext(episode.copy(id = "second")))
        assertFalse(episode.canSeedWatchNext(Title("Series", "Series", "show")))
    }

    @Test fun mixedHeightsKeepTheSelectedShelfJustBelowTheHeader() {
        val offsets = shelfOffsets(-1, intArrayOf(454, 217, 298, 298, 217), 66, 540, 180)
        assertArrayEquals(intArrayOf(0, 388, 605, 903, 1124), offsets)
        assertEquals(0f, shelfTranslation(-1f, -1, offsets), 0.001f)
        assertEquals(-496.5f, shelfTranslation(.5f, -1, offsets), 0.001f)
        assertEquals(-903f, shelfTranslation(2f, -1, offsets), 0.001f)
        assertEquals(-1124f, shelfTranslation(3f, -1, offsets), 0.001f)
    }

    @Test fun windowShiftsKeepTheSameRowsOnScreen() {
        val all = shelfOffsets(-1, intArrayOf(454, 217, 298, 298, 217, 217), 66, 540, 180)
        val trimmed = shelfOffsets(1, intArrayOf(298, 298, 217, 217), 66, 540, 180)
        for (at in listOf(1f, 1.5f, 2f, 3f, 4f)) {
            assertEquals(454 + 217 + shelfTranslation(at, -1, all), shelfTranslation(at, 1, trimmed), 0.001f)
        }
    }

    @Test fun windowCoversTheDestinationAndStaysBoundedOnKeyRepeat() {
        for (last in listOf(-1, 0, 1, 5, 100)) for (target in -1..last) {
            for (anchor in listOf(-1, target, last)) {
                val range = shelfWindow(anchor, target, last, 3)
                assertTrue(range.first >= -1 && range.last <= last)
                assertTrue(target in range && minOf(last, target + 2) in range)
                assertTrue(range.count() <= 7)
            }
        }
        assertEquals(-1..-1, shelfWindow(-1, -1, -1, 3))
        assertArrayEquals(intArrayOf(0), shelfOffsets(-1, intArrayOf(454), 66, 540, 180))
    }

    @Test fun reversingThroughTheTopRowsKeepsTheirArtworkMounted() {
        val window = shelfWindow(0, 0, 20, 3)
        assertEquals(-1..4, window)
        for (from in 0..2) for (to in 0..2) {
            assertEquals(window, shelfWindow(from, to, 20, 3))
        }
    }

    @Test fun artworkFitsZoomedCardsAndUsesTheRightFallback() {
        val item = Title("Sample", "Movie", poster = "portrait", backdrop = "wide")
        assertEquals("portrait", CardArt.POSTER.path(item))
        assertEquals("wide", CardArt.WIDE.path(item))
        assertEquals("wide", CardArt.POSTER.path(item.copy(poster = null)))
        assertEquals("portrait", CardArt.WIDE.path(item.copy(backdrop = null)))
        assertNull(CardArt.WIDE.path(item.copy(backdrop = null, poster = null)))
        assertEquals(280, CardArt.POSTER.pixels(2f))
        assertEquals(441, CardArt.WIDE.pixels(2f))
        assertEquals(300, CardArt.POSTER.pixels(4f))
        assertEquals(480, CardArt.WIDE.pixels(4f))
    }
}
