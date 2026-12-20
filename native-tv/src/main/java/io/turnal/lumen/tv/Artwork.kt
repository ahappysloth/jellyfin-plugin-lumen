package io.turnal.lumen.tv

import androidx.compose.foundation.background
import androidx.compose.foundation.Image
import androidx.compose.ui.Alignment
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.layout.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.drawscope.CanvasDrawScope
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.Density
import androidx.compose.ui.geometry.Size
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.*
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import coil.ImageLoader
import coil.compose.AsyncImage
import coil.request.CachePolicy
import coil.request.ImageRequest
import coil.size.Scale
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.ui.platform.LocalDensity
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlin.math.*
import kotlin.random.Random

internal val LocalArtwork = staticCompositionLocalOf<ImageLoader?> { null }

internal const val CardZoom = 1.06f

internal enum class CardArt(val width: Int, val height: Int, private val maxWidth: Int) {
    POSTER(132, 198, 300), WIDE(208, 117, 480);

    fun path(title: Title) = if (this == POSTER) title.poster ?: title.backdrop else title.backdrop ?: title.poster

    fun pixels(density: Float) = (width * CardZoom * density).roundToInt().coerceIn(1, maxWidth)

    // Explicit sizes let Coil reuse the same decode for prefetch and display, including catalog images
    // that ignore Jellyfin's maxWidth parameter.
    fun request(context: android.content.Context, client: Jellyfin, path: String, density: Float): ImageRequest {
        val px = pixels(density)
        return ImageRequest.Builder(context).data(client.art(path, px))
            .size(px, (px * height / width).coerceAtLeast(1)).scale(Scale.FILL).build()
    }
}

@Composable
internal fun PreloadArt(client: Jellyfin?, shelf: Shelf, position: Int, scroll: LazyListState) {
    val loader = LocalArtwork.current ?: return
    val context = LocalContext.current
    val density = LocalDensity.current.density
    if (client == null) return
    LaunchedEffect(client, shelf, position, density, scroll) {
        delay(260)
        snapshotFlow { scroll.isScrollInProgress }.first { !it }
        val last = scroll.layoutInfo.visibleItemsInfo.lastOrNull()?.index ?: return@LaunchedEffect
        val art = if (shelf.ranked) CardArt.POSTER else CardArt.WIDE
        for (i in last + 1..minOf(last + 2, shelf.titles.lastIndex)) {
            val path = art.path(shelf.titles[i]) ?: continue
            loader.execute(art.request(context, client, path, density))
        }
    }
}

@Composable
internal fun Artwork(client: Jellyfin?, title: Title, poster: Boolean = false, large: Boolean = false) {
    val art = if (poster) CardArt.POSTER else CardArt.WIDE
    val path = art.path(title)
    val loader = LocalArtwork.current
    var unavailable by remember(client, path) { mutableStateOf(false) }
    if (client == null || path == null || loader == null || unavailable) {
        Landscape(if (client == null) title.scene else title.name.hashCode().ushr(1), poster, large)
        return
    }
    val context = LocalContext.current
    val density = LocalDensity.current.density
    val model = remember(client, path, art, large, density, context) {
        if (large) client.art(path, 1280) else art.request(context, client, path, density)
    }
    AsyncImage(
        model = model, imageLoader = loader, contentDescription = null, contentScale = ContentScale.Crop,
        onError = { unavailable = true },
        modifier = Modifier.fillMaxSize().background(Color(0xff181818)),
    )
}

@Composable
internal fun rememberArtwork(client: Jellyfin?): ImageLoader? {
    val context = LocalContext.current
    val loader = remember(client) {
        client?.let {
            ImageLoader.Builder(context).okHttpClient(it.http).diskCachePolicy(CachePolicy.DISABLED).build()
        }
    }
    DisposableEffect(loader) { onDispose { loader?.shutdown() } }
    return loader
}

@Composable
internal fun Glyph(icon: Int, tint: Color) {
    Image(painterResource(icon), contentDescription = null, modifier = Modifier.size(18.dp),
        colorFilter = ColorFilter.tint(tint))
}

@Composable
internal fun Brand(large: Boolean = false) {
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(if (large) 14.dp else 6.dp)) {
        Image(painterResource(R.drawable.mark), contentDescription = null, modifier = Modifier.size(if (large) 56.dp else 32.dp))
        Text("Lumen", fontSize = if (large) 30.sp else 18.sp,
            fontWeight = if (large) FontWeight.Bold else FontWeight.SemiBold,
            letterSpacing = if (large) (-.6).sp else (-.36).sp, color = Color.White)
    }
}

@Composable
internal fun TitleHeading(title: Title, client: Jellyfin?) {
    val loader = LocalArtwork.current
    val logo = title.logo
    var ready by remember(logo) { mutableStateOf(false) }
    Box(contentAlignment = Alignment.BottomStart) {
        if (logo != null && client != null && loader != null) {
            AsyncImage(model = client.art(logo, 720), imageLoader = loader, contentDescription = title.name,
                onSuccess = { ready = true }, onError = { ready = false },
                modifier = Modifier.sizeIn(maxWidth = 360.dp, maxHeight = 84.dp),
                alignment = Alignment.BottomStart, contentScale = ContentScale.Fit)
        }
        if (!ready) Text(title.name, fontWeight = FontWeight.SemiBold, fontSize = 42.sp,
            letterSpacing = (-1).sp, lineHeight = 44.sp, color = Color.White,
            maxLines = 2, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
internal fun Scrim() {
    Box(Modifier.fillMaxSize().background(Brush.horizontalGradient(
        0f to Ink.copy(alpha = .92f), .3f to Ink.copy(alpha = .55f), .62f to Color.Transparent
    )).background(Brush.verticalGradient(0f to Color.Black.copy(alpha = .45f), .3f to Color.Transparent,
        .58f to Color.Transparent, .82f to Ink.copy(alpha = .6f), 1f to Ink)))
}

private val skies = listOf(
    0xff392b56 to 0xffff905c, 0xff122e4d to 0xff74dddf,
    0xff19315b to 0xff99b9fc, 0xff284440 to 0xffe7ca89,
    0xff682046 to 0xfffda290, 0xff133645 to 0xff65b5d0,
    0xff433976 to 0xfff0baff, 0xff172940 to 0xffcce6ff,
    0xff5c3047 to 0xffedb975, 0xff171447 to 0xffb08acb,
)

private data class Scene(val seed: Int, val width: Int, val height: Int)

// Ranked rows reuse scenery. Keep a bounded bitmap cache instead of drawing paths on every scroll frame.
private val scenes = object : android.util.LruCache<Scene, ImageBitmap>(8 * 1024 * 1024) {
    override fun sizeOf(key: Scene, value: ImageBitmap) = value.width * value.height * 4
}

@Composable
internal fun Landscape(scene: Int, poster: Boolean = false, large: Boolean = true) {
    val key = when {
        large -> Scene(scene, 960, 510)
        poster -> Scene(scene, 244, 366)
        else -> Scene(scene, 352, 198)
    }
    val image by produceState(scenes.get(key), key) {
        value = scenes.get(key) ?: withContext(Dispatchers.Default) {
            renderLandscape(key).also { scenes.put(key, it) }
        }
    }
    image?.let { Image(it, contentDescription = null, modifier = Modifier.fillMaxSize(), contentScale = ContentScale.Crop) }
}

private fun renderLandscape(key: Scene): ImageBitmap {
    val scene = key.seed
    val bitmap = ImageBitmap(key.width, key.height)
    CanvasDrawScope().draw(Density(1f), LayoutDirection.Ltr, Canvas(bitmap), Size(key.width.toFloat(), key.height.toFloat())) {
        val (a, b) = skies[scene % skies.size]
        val sky = Color(a)
        val glow = Color(b)
        val random = Random(scene)
        val sun = Offset(size.width * (if (key.width == 960) .73f else .55f), size.height * .41f)
        val gradient = Brush.radialGradient(listOf(Color(0xffffe2af), glow, sky), sun, size.height * .77f)
        val ridges = List(5) { layer ->
            val phase = random.nextFloat() * 6
            val peak = random.nextFloat() * .24f
            Path().apply {
                moveTo(0f, size.height)
                for (step in 0..200) {
                    val x = step / 200f
                    val y = .52f + .09f * layer + .082f * sin(phase + 9*x) + .04f * sin(26*x + phase)
                    val crag = max(0f, .25f - abs(x - .9f + peak) * 1.8f)
                    lineTo(x * size.width, size.height * (y - crag + random.nextFloat() * .027f))
                }
                lineTo(size.width, size.height)
                close()
            }
        }
        val stars = List(80) { Offset(random.nextFloat() * size.width, random.nextFloat() * size.height * .32f) }
        drawRect(gradient)
        stars.forEach { drawCircle(Color.White.copy(alpha = .55f), .9f, it) }
        drawCircle(Color(0xffffefcd), size.minDimension * .115f, sun)
        ridges.forEachIndexed { i, path ->
            drawPath(path, lerp(lerp(glow, sky, .4f), Ink, .22f * i))
        }
    }
    bitmap.prepareToDraw()
    return bitmap
}
