package io.turnal.lumen.tv

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.delay
import kotlin.math.floor

// Row -1 is the hero. Keep the visible rows plus a little room to reverse direction.
// During key repeat, cover both ends of the move without retaining the whole traversal.
internal fun shelfWindow(anchor: Int, destination: Int, last: Int, visible: Int): IntRange {
    // At either end, retain the same neighbors when reversing direction. In particular,
    // traversing Continue Watching and both Top 10 rows should not evict and rebuild the hero.
    val buffered = when (anchor) {
        -1 -> -1
        in 0..2 -> 1
        else -> minOf(anchor, maxOf(1, last - visible))
    }
    val center = buffered.coerceIn(destination - 2, destination + 2)
    val first = (center - 2).coerceAtLeast(-1)
    val end = (maxOf(center + 1, destination) + visible - 1).coerceAtMost(last)
    return first..end
}

// Offsets come from measured heights, including the taller Top 10 rows and scaled fonts.
internal fun shelfOffsets(first: Int, heights: IntArray, header: Int, viewport: Int, bottom: Int): IntArray {
    val end = heights.sum() + bottom - viewport
    var y = 0
    return IntArray(heights.size) { index ->
        val target = if (first + index == -1) 0 else y - header
        y += heights[index]
        minOf(target, end).coerceAtLeast(if (first == -1) 0 else -header)
    }
}

internal fun shelfTranslation(row: Float, first: Int, offsets: IntArray): Float {
    val index = (row - first).coerceIn(0f, offsets.lastIndex.toFloat())
    val low = floor(index).toInt()
    val high = (low + 1).coerceAtMost(offsets.lastIndex)
    return -(offsets[low] + (offsets[high] - offsets[low]) * (index - low))
}

@Composable
internal fun HomeRows(destination: Int, last: Int, visible: Int, content: @Composable (Int) -> Unit) {
    val scroll = remember { Animatable(destination.toFloat()) }
    var settled by remember { mutableIntStateOf(destination) }
    var warm by remember { mutableStateOf(false) }
    val revealing = LocalRevealingHome.current
    LaunchedEffect(destination, revealing) {
        if (revealing && destination == -1) return@LaunchedEffect
        if (scroll.value != destination.toFloat()) scroll.animateTo(destination.toFloat(), tween(230))
        // Defer composing the next offscreen strip until the remote settles.
        delay(90)
        settled = destination
        warm = true
    }
    val rows = if (!warm && destination == -1 && settled == -1) -1..minOf(0, last)
        else shelfWindow(settled, destination, last, visible)
    Layout(modifier = Modifier.fillMaxSize().clipToBounds(), content = {
        for (index in rows) key(index) { Box { content(index) } }
    }) { children, constraints ->
        val width = constraints.maxWidth
        val height = constraints.maxHeight
        val childConstraints = Constraints.fixedWidth(width)
        val strips = children.map { it.measure(childConstraints) }
        val offsets = shelfOffsets(rows.first, IntArray(strips.size) { strips[it].height },
            HeaderHeight.roundToPx(), height, 180.dp.roundToPx())
        layout(width, height) {
            var y = 0
            for (strip in strips) {
                // Reading the animation only in the layer keeps measure and composition off the frame path.
                strip.placeWithLayer(0, y) { translationY = shelfTranslation(scroll.value, rows.first, offsets) }
                y += strip.height
            }
        }
    }
}
