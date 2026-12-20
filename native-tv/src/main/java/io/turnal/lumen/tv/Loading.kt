package io.turnal.lumen.tv

import androidx.compose.animation.core.*
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.blur
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shadow
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.inset
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull

private val brandEase = CubicBezierEasing(.22f, 1f, .36f, 1f)
private val liftEase = CubicBezierEasing(.76f, 0f, .24f, 1f)

// Keep the same timing as the web veil. Home loads underneath it.
@Composable
internal fun StartupVeil(ready: Boolean) {
    var finished by remember { mutableStateOf(false) }
    if (finished) return
    val canLift by rememberUpdatedState(ready)
    val enter = remember { Animatable(0f) }
    val lift = remember { Animatable(0f) }
    LaunchedEffect(Unit) {
        enter.animateTo(1f, tween(600, easing = brandEase))
        // Reveal the existing loading and recovery UI even if the server is slow.
        withTimeoutOrNull(7900) { snapshotFlow { canLift }.first { it } }
        lift.animateTo(1f, tween(850, easing = LinearEasing))
        finished = true
    }
    Box(Modifier.fillMaxSize().graphicsLayer {
        translationY = -(size.height + 40.dp.toPx()) * liftEase.transform(lift.value)
    }.background(Color.Black).drawBehind {
        val edge = 3.dp.toPx()
        val glow = 32.dp.toPx()
        drawRect(Accent, Offset(0f, size.height - edge), Size(size.width, edge))
        drawRect(Brush.verticalGradient(listOf(Accent.copy(alpha = .48f), Color.Transparent),
            size.height, size.height + glow), Offset(0f, size.height), Size(size.width, glow))
    }, contentAlignment = Alignment.Center) {
        Box(Modifier.graphicsLayer {
            alpha = enter.value * (1f - (lift.value * 850 / 350).coerceAtMost(1f))
            scaleX = .94f + .06f * enter.value
            scaleY = scaleX
            translationY = -24.dp.toPx() * brandEase.transform((lift.value * 850 / 500).coerceAtMost(1f))
        }) { Brand(large = true) }
    }
}

@Composable
internal fun PlaybackLoading(title: Title, client: Jellyfin?, transition: Boolean = false) {
    // Keep a quick episode cut from competing with a full-screen image decode and blur.
    var backdrop by remember(transition) { mutableStateOf(!transition) }
    if (!backdrop) LaunchedEffect(Unit) {
        kotlinx.coroutines.delay(400)
        backdrop = true
    }
    val loader = LocalArtwork.current
    Box(Modifier.fillMaxSize().background(Color.Black), contentAlignment = Alignment.Center) {
        // Reuse the hero image. Blur only the static layer, never the spinning arc.
        if (backdrop) Box(Modifier.fillMaxSize().graphicsLayer { scaleX = 1.08f; scaleY = 1.08f }.blur(18.dp)) {
            if (client == null) Landscape(title.scene)
            else if (loader != null && title.backdrop != null) {
                AsyncImage(model = client.art(title.backdrop, 1280), imageLoader = loader,
                    contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
            }
        }
        Spacer(Modifier.fillMaxSize().background(Color.Black.copy(alpha = .55f)))
        Column(Modifier.padding(horizontal = Gutter), horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(18.dp)) {
            val rotation by rememberInfiniteTransition(label = "Playback").animateFloat(
                initialValue = 0f, targetValue = 360f,
                animationSpec = infiniteRepeatable(tween(700, easing = LinearEasing)), label = "Spinner")
            Canvas(Modifier.size(44.dp).semantics { contentDescription = "Starting playback" }
                .graphicsLayer { rotationZ = rotation }) {
                val stroke = 3.dp.toPx()
                inset(stroke / 2) { drawArc(Color.White, 45f, 270f, false, style = Stroke(stroke)) }
            }
            Text(title.name, color = Color.White, fontWeight = FontWeight.Bold, fontSize = 24.sp,
                letterSpacing = (-.48).sp, textAlign = TextAlign.Center, maxLines = 2,
                overflow = TextOverflow.Ellipsis, style = androidx.compose.ui.text.TextStyle(
                    fontFamily = Inter, shadow = Shadow(Color.Black.copy(alpha = .6f), blurRadius = 16f)))
        }
    }
}
