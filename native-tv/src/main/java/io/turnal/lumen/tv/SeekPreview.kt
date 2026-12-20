package io.turnal.lumen.tv

import android.content.Context
import android.graphics.drawable.BitmapDrawable
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import coil.ImageLoader
import coil.request.CachePolicy
import coil.request.ErrorResult
import coil.request.ImageRequest
import coil.request.SuccessResult
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * The playing item's Trickplay tiles. A tile is one large image holding many thumbnails, so it is decoded once and
 * each preview is a crop of it. Only the tile being scrubbed and its neighbors stay in memory.
 */
internal class Tiles(val info: Trickplay, private val loader: ImageLoader, private val context: Context,
                     private val url: (Int) -> String) {
    private val images = mutableStateMapOf<Int, ImageBitmap>()
    private val failed = HashSet<Int>()

    operator fun get(tile: Int) = images[tile]

    // Cancelled with its caller, so tiles skipped during a fast scrub are never downloaded.
    suspend fun load(tile: Int) {
        if (tile in images || tile in failed) return
        val result = loader.execute(ImageRequest.Builder(context).data(url(tile)).size(1920, 1080)
            .memoryCachePolicy(CachePolicy.DISABLED).build())
        val bitmap = ((result as? SuccessResult)?.drawable as? BitmapDrawable)?.bitmap
        if (bitmap == null) {
            if (result is ErrorResult) failed += tile
            return
        }
        images.keys.filter { abs(it - tile) > 1 }.forEach(images::remove)
        images[tile] = bitmap.asImageBitmap()
    }

    fun clear() = images.clear()
}

@Composable
internal fun rememberTiles(client: Jellyfin?, item: org.json.JSONObject?, itemId: String?, sourceId: String?): Tiles? {
    val loader = LocalArtwork.current
    val context = androidx.compose.ui.platform.LocalContext.current.applicationContext
    val tiles = remember(client, item, itemId, sourceId, loader) {
        val info = trickplay(item, sourceId)
        if (client == null || loader == null || itemId == null || info == null) null
        else Tiles(info, loader, context) { "${client.base}/${info.tilePath(itemId, sourceId, it)}" }
    }
    DisposableEffect(tiles) { onDispose { tiles?.clear() } }
    return tiles
}

/** The thumbnail for [ms]. The previous one stays up while the next tile downloads, so scrubbing never flashes. */
@Composable
internal fun SeekThumbnail(tiles: Tiles, ms: Long, modifier: Modifier = Modifier) {
    val info = tiles.info
    val frame = info.frame(ms)
    LaunchedEffect(tiles, frame.tile) { tiles.load(frame.tile) }
    val last = remember(tiles) { arrayOfNulls<Pair<ImageBitmap, Frame>>(1) }
    tiles[frame.tile]?.let { last[0] = it to frame }
    val shown = last[0]
    Canvas(modifier.fillMaxWidth().aspectRatio(info.width.toFloat() / info.height)
        .clip(RoundedCornerShape(8.dp)).background(Color.Black)) {
        val (image, at) = shown ?: return@Canvas
        // A decoder may hand back a smaller bitmap than the tile's nominal size.
        val scale = image.width.toFloat() / (info.columns * info.width)
        val source = IntSize((info.width * scale).roundToInt(), (info.height * scale).roundToInt())
        val offset = IntOffset((at.x * scale).roundToInt(), (at.y * scale).roundToInt())
        if (offset.x + source.width > image.width || offset.y + source.height > image.height) return@Canvas
        drawImage(image, offset, source, dstSize = IntSize(size.width.roundToInt(), size.height.roundToInt()),
            filterQuality = FilterQuality.Low)
    }
}
