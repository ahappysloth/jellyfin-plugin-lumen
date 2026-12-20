package io.turnal.lumen.tv

import android.view.TextureView
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.tv.material3.Text
import kotlinx.coroutines.delay
import okhttp3.OkHttpClient

internal val publicClips by lazy {
    OkHttpClient.Builder().followRedirects(false).followSslRedirects(false).build()
}

internal class PreviewSound {
    var muted by mutableStateOf(false)
        private set
    val level get() = if (muted) 0f else 1f
    val label get() = if (muted) "Unmute" else "Mute"

    fun toggle() { muted = !muted }
}

internal val LocalPreviewSound = staticCompositionLocalOf<PreviewSound> { error("Missing preview sound") }

internal fun Trailer.uri(client: Jellyfin?) = when {
    client == null -> "asset:///preview.mp4"
    localId != null -> client.stream(localId)
    else -> remote
}

@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
@Composable
internal fun TrailerPreview(title: Title, client: Jellyfin?, seconds: Int) {
    val level = LocalPreviewSound.current.level
    val context = LocalContext.current
    val state by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    if (state != Lifecycle.State.RESUMED) return
    var due by remember { mutableStateOf(false) }
    var finished by remember { mutableStateOf(false) }
    var ready by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        delay(seconds * 1000L)
        due = true
    }
    if (!due || finished || LocalRevealingHome.current) return
    val trailer = title.trailer
    val uri = (trailer ?: Trailer()).uri(client) ?: return
    val player = remember {
        val builder = ExoPlayer.Builder(context)
        if (client != null) {
            // IMDb previews must never receive Jellyfin's authorization header.
            val http = if (trailer?.localId != null) client.http else publicClips
            builder.setMediaSourceFactory(DefaultMediaSourceFactory(OkHttpDataSource.Factory(http)))
        }
        builder.build()
    }
    DisposableEffect(player) {
        player.addListener(object : Player.Listener {
            override fun onRenderedFirstFrame() { ready = true }
            override fun onPlayerError(error: PlaybackException) { finished = true }
            override fun onPlaybackStateChanged(playbackState: Int) {
                if (playbackState == Player.STATE_ENDED ||
                    (playbackState == Player.STATE_READY && !player.currentTracks.isTypeSelected(C.TRACK_TYPE_VIDEO)))
                    finished = true
            }
        })
        player.volume = 0f
        player.setMediaItem(MediaItem.fromUri(uri))
        player.prepare()
        player.playWhenReady = true
        onDispose { player.release() }
    }
    SideEffect { player.volume = if (ready) level else 0f }
    // A TextureView follows Compose clipping and leaves the text, scrim and controls above the video.
    BoxWithConstraints(Modifier.fillMaxSize().clipToBounds().alpha(if (ready) 1f else 0f),
        contentAlignment = Alignment.Center) {
        val width = maxOf(maxWidth, maxHeight * 16f / 9)
        AndroidView(modifier = Modifier.requiredSize(width, width * 9 / 16f),
            factory = { TextureView(it).also(player::setVideoTextureView) })
    }
}

@Composable
internal fun PreviewMute(modifier: Modifier, focused: Boolean, toggle: () -> Unit) {
    val sound = LocalPreviewSound.current
    val fg = if (focused) Ink else Color.White
    Row(modifier.background(if (focused) Color.White else Color.Black.copy(.6f), RoundedCornerShape(24.dp))
        .semantics { selected = focused; contentDescription = "${sound.label} trailer" }
        .clickable(onClick = toggle).padding(horizontal = 13.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(9.dp)) {
        Glyph(if (sound.muted) R.drawable.ic_mute else R.drawable.ic_volume, fg)
        Text(sound.label, fontSize = 13.sp, color = fg)
    }
}
