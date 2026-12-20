package io.turnal.lumen.tv

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import android.os.SystemClock
import android.util.Log
import androidx.media3.common.C
import androidx.media3.common.MimeTypes
import androidx.media3.common.Tracks
import androidx.media3.common.TrackSelectionOverride
import kotlinx.coroutines.delay
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.ui.PlayerView
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException

internal data class PlayTarget(val title: Title, val fromStart: Boolean = false)

private class PlaybackSurface(val player: ExoPlayer) {
    var overlay by mutableStateOf(false)
}

@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
@Composable
internal fun Playback(request: PlayTarget, client: Jellyfin?, close: () -> Unit) {
    val profile = LocalProfileSettings.current
    val prefs = remember { PlayerPreferences(profile) }
    var current by remember(request) { mutableStateOf(request) }
    var preload by remember(request) { mutableStateOf<EpisodeStart?>(null) }
    // Keep the video surface and player alive across episodes. Each item owns its own
    // listeners and progress reports, and only the outer screen releases the decoder.
    val context = LocalContext.current
    val renderers = remember { CaptionRenderers(context) }
    val surface = remember(client, request) {
        val builder = ExoPlayer.Builder(context, renderers)
        if (client != null) {
            val clip = request.title.kind == "Trailer" && request.title.trailer?.remote != null
            val http = if (clip) publicClips else client.http
            builder.setMediaSourceFactory(DefaultMediaSourceFactory(OkHttpDataSource.Factory(http)))
        }
        PlaybackSurface(builder.build())
    }
    DisposableEffect(surface) { onDispose { surface.player.release() } }
    LaunchedEffect(surface, prefs.offsetMs, prefs.speed) {
        renderers.delayMs = prefs.offsetMs
        if (surface.player.playbackParameters.speed != prefs.speed) surface.player.setPlaybackSpeed(prefs.speed)
    }
    Box(Modifier.fillMaxSize().background(Color.Black)) {
        AndroidView(modifier = Modifier.fillMaxSize(), factory = {
            PlayerView(it).apply {
                useController = false
                isFocusable = false
                keepScreenOn = true
            }
        }, update = {
            it.player = surface.player
            it.resizeMode = prefs.resizeMode
            it.subtitleView?.setBottomPaddingFraction(if (surface.overlay) .30f else .08f)
        }, onRelease = { it.player = null })
        key(current, surface) {
            PlayOne(current, client, prefs, surface, preload, close) { next, data ->
                preload = data
                current = PlayTarget(next)
            }
        }
    }
}

@Composable
private fun PlayOne(request: PlayTarget, client: Jellyfin?, prefs: PlayerPreferences, surface: PlaybackSurface,
                    preloaded: EpisodeStart?, close: () -> Unit, next: (Title, EpisodeStart) -> Unit) {
    val original = request.title
    val findEpisode = client != null && original.kind == "Series"
    var resolved by remember(original) { mutableStateOf(original.takeUnless { findEpisode }) }
    var missingEpisode by remember(original) { mutableStateOf(false) }
    LaunchedEffect(original) {
        if (findEpisode) {
            try {
                resolved = client!!.seriesTarget(requireNotNull(original.id))
                missingEpisode = resolved == null
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (_: Exception) {
                missingEpisode = true
            }
        }
    }
    BackHandler(onBack = close)
    if (missingEpisode) {
        Welcome {
            Heading("Couldn’t find a playable episode")
            Action("Back", first = true, click = close)
        }
        return
    }
    val title = resolved
    val clip = title?.kind == "Trailer" && title.trailer != null
    val storage = LocalProfileSettings.current
    val queue = remember { EpisodeQueue() }
    var metadata by remember { mutableStateOf(preloaded?.metadata) }
    var followingData by remember { mutableStateOf<org.json.JSONObject?>(null) }
    val series = title?.seriesId ?: metadata?.text("SeriesId")?.ifBlank { null }
    var selected by remember { mutableStateOf<Options?>(null) }
    // Metadata is optional. Never wait on it for a movie or a show with no saved tracks.
    LaunchedEffect(title) {
        prefs.offsetMs = 0
        if (title?.id != null && client != null && !clip && metadata == null)
            metadata = optionalSection { client.request("Items/${title.id}") } ?: org.json.JSONObject()
    }
    LaunchedEffect(series, title) {
        if (title?.kind == "Episode" && series != null && client != null && title.id != null) {
            val following = optionalSection { client.following(series, title.id) }
            queue.next = following
            if (following != null) {
                delay(1500)
                followingData = optionalSection { client.request("Items/${following.id}") }
            }
        }
    }
    val rememberTracks = storage != null && series != null &&
        (storage.contains("audio.$series") || storage.contains("sub.$series"))
    fun episodeOptions(data: org.json.JSONObject?, quality: Quality): Options {
        val tracks = if (rememberTracks && data != null) storage!!.restoreTracks(series!!, data) else Options()
        return tracks.copy(quality = quality)
    }
    val options = selected ?: episodeOptions(metadata, preloaded?.quality ?: Quality.AUTO)
    var prepared by remember(options, queue.next) { mutableStateOf<PreparedStream?>(null) }
    val prepare = queue.prepareNext || queue.nextFocused
    LaunchedEffect(prepare, followingData, options, queue.next) {
        val id = queue.next?.id ?: return@LaunchedEffect
        if (!prepare || client == null || followingData == null) return@LaunchedEffect
        val desired = episodeOptions(followingData, options.quality)
        if (prepared?.usable(id, desired, SystemClock.elapsedRealtime()) != null) return@LaunchedEffect
        val source = optionalSection { client.negotiate(id, desired) } ?: return@LaunchedEffect
        prepared = PreparedStream(source, desired, SystemClock.elapsedRealtime())
    }
    fun advance() {
        val following = queue.next ?: return
        if (queue.advance) return
        queue.advance = true
        next(following, EpisodeStart(followingData, options.quality, prepared))
    }
    var position by remember(title) {
        mutableLongStateOf(if (client == null || request.fromStart || clip || title == null) 0L else client.resumePosition(title))
    }
    var paused by remember { mutableStateOf(false) }
    var failure by remember { mutableStateOf(false) }
    var attempt by remember { mutableIntStateOf(0) }
    if (rememberTracks && selected == null && metadata == null) {
        PlaybackLoading(original, client)
        return
    }
    key(options, attempt) {
        val firstFrame = remember { mutableStateOf(false) }
        val startedAt = remember { SystemClock.elapsedRealtime() }
        val ready = remember {
            if (attempt == 0 && selected == null)
                preloaded?.prepared?.usable(title?.id, options, SystemClock.elapsedRealtime()) else null
        }
        var stream by remember { mutableStateOf(ready) }
        LaunchedEffect(title) {
            if (title != null && client != null && !clip) try {
                val source = ready ?: client.negotiate(requireNotNull(title.id), options)
                if (ready != null) Log.i("LumenTV", "Using prepared episode")
                stream = source
                selected = options
                queue.markers = optionalSection { client.request("MediaSegments/${source.sourceId}").segments() }.orEmpty()
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) {
                if (options.convertAudio && !options.convertVideo)
                    selected = options.copy(fallback = true, convertAudio = false)
                else failure = true
            }
        }
        when {
            failure -> Welcome {
                Heading("Playback unavailable")
                Text("Try again or check Jellyfin’s transcoding settings.", color = Muted)
                Row(horizontalArrangement = Arrangement.spacedBy(18.dp)) {
                    Action("Back", first = true, click = close)
                    Action("Retry") { selected = Options(); failure = false; attempt++ }
                }
            }
            title != null && (client == null || clip || stream != null) ->
                Video(surface, title, client, stream, options, position, paused, startedAt, firstFrame,
                    prefs, queue, metadata, ::advance, close) { choice, at, stopped ->
                    if (choice != null && series != null && stream != null)
                        storage?.saveTracks(series, stream!!, options, choice)
                    position = at
                    paused = stopped
                    // A prepared URL may expire or refer to a file that changed. Retry fresh once.
                    if (ready != null && !firstFrame.value && choice == null) {
                        selected = options
                        attempt++
                    } else if (choice == null) failure = true else selected = choice
                }
        }
        // One continuous overlay across episode lookup, negotiation and decoder startup.
        if (!failure && !firstFrame.value) PlaybackLoading(original, client, transition = preloaded != null)
    }
}

@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
@Composable
private fun Video(surface: PlaybackSurface, title: Title, client: Jellyfin?, stream: Stream?, options: Options, start: Long,
                  paused: Boolean, startedAt: Long, firstFrame: MutableState<Boolean>,
                  prefs: PlayerPreferences, queue: EpisodeQueue, metadata: org.json.JSONObject?, advance: () -> Unit,
                  close: () -> Unit, change: (Options?, Long, Boolean) -> Unit) {
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val player = surface.player
    if (stream == null && title.kind == "Trailer") {
        val level = LocalPreviewSound.current.level
        SideEffect { player.volume = level }
    }
    val currentAdvance by rememberUpdatedState(advance)
    val watchNext = LocalWatchNext.current
    var started by firstFrame
    var failed by remember { mutableStateOf(false) }
    var ended by remember { mutableStateOf(false) }
    fun report(event: Event) {
        if (started && stream != null && client != null) {
            val complete = ended || (queue.advance && queue.credits)
            val at = if (complete && player.duration > 0) player.duration else player.currentPosition
            client.report(stream, event, at, !player.playWhenReady, failed)
            if (event == Event.STOP) client.savePosition(stream.itemId, if (complete) 0L else at)
            if (!failed && (event == Event.STOP || !player.playWhenReady))
                watchNext?.record(title, at, player.duration, complete, queue.next)
        }
    }
    DisposableEffect(player, lifecycle) {
        val listener = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_PAUSE) player.pause()
        }
        lifecycle.addObserver(listener)
        val events = object : Player.Listener {
            override fun onRenderedFirstFrame() {
                if (!started) {
                    started = true
                    Log.i("LumenTV", "First frame ${SystemClock.elapsedRealtime() - startedAt}ms, " +
                        when { stream == null && client != null -> "trailer"; stream == null -> "offline"; stream.transcode -> "HLS"; else -> "direct" })
                    report(Event.START)
                }
            }
            override fun onPlayerError(error: PlaybackException) = retry(error.errorCodeName)
            private fun retry(reason: String, videoSelected: Boolean = false) {
                if (failed) return
                failed = true
                Log.w("LumenTV", "Player error $reason")
                val retry = when {
                    // Our TS profile only accepts H.264. Other video needs the bounded compatibility transcode.
                    stream?.transcode == false && videoSelected ->
                        options.audioFallback(player.videoFormat?.sampleMimeType)
                    stream?.transcode == false || options.convertAudio && !options.convertVideo ->
                        options.copy(fallback = true, convertAudio = false)
                    else -> null
                }
                change(retry, if (started) player.currentPosition else start, !player.playWhenReady)
            }
            override fun onPlayWhenReadyChanged(playWhenReady: Boolean, reason: Int) = report(Event.UPDATE)
            override fun onPositionDiscontinuity(oldPosition: Player.PositionInfo, newPosition: Player.PositionInfo, reason: Int) {
                if (reason == Player.DISCONTINUITY_REASON_SEEK) report(Event.UPDATE)
            }
            override fun onTracksChanged(tracks: Tracks) {
                if (stream == null || stream.transcode) return
                val ordinal = stream.audio.indexOfFirst { it.index == stream.audioIndex }
                val audio = tracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }
                    .flatMap { group -> (0 until group.length).map { group to it } }
                val (group, i) = audio.getOrNull(ordinal) ?: return
                if (!group.isTrackSelected(i) && group.isTrackSupported(i)) {
                    player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
                        .setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, i)).build()
                }
            }
            override fun onPlaybackStateChanged(state: Int) {
                // Media3 can become ready with audio alone instead of reporting a video decoder error.
                if (state == Player.STATE_READY && stream != null) {
                    val tracks = player.currentTracks
                    val audio = tracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }
                        .flatMap { group -> (0 until group.length).map { group.isTrackSelected(it) } }
                    val expected = stream.audio.indexOfFirst { it.index == stream.audioIndex }
                    val video = tracks.isTypeSelected(C.TRACK_TYPE_VIDEO)
                    if (missingRenderer(video, stream.audio.isNotEmpty(), audio, if (stream.transcode) -1 else expected))
                        retry("Missing playback track", video)
                }
                if (state == Player.STATE_ENDED) {
                    ended = true
                    if (prefs.autoplay && queue.next != null && !queue.dismissed) currentAdvance() else close()
                }
            }
        }
        val media = MediaItem.Builder().setUri(stream?.url ?: title.trailer?.uri(client) ?: "asset:///preview.mp4")
        val caption = stream?.captionUrl
        if (caption != null) {
            media.setSubtitleConfigurations(listOf(MediaItem.SubtitleConfiguration.Builder(android.net.Uri.parse(caption))
                .setMimeType(MimeTypes.TEXT_VTT).setLanguage("und").setSelectionFlags(C.SELECTION_FLAG_DEFAULT)
                .setLabel(stream.sub?.label).build()))
        }
        // Default Jellyfin and embedded tracks can be in an unrelated language. Only show a chosen track.
        player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
            .clearOverridesOfType(C.TRACK_TYPE_AUDIO)
            .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, caption == null).setPreferredTextLanguage("und").build()
        player.setMediaItem(media.build(), start)
        player.addListener(events)
        player.prepare()
        player.playWhenReady = !paused && lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)
        onDispose {
            report(Event.STOP)
            lifecycle.removeObserver(listener)
            player.removeListener(events)
            player.pause()
            if (!queue.advance) player.stop()
            surface.overlay = false
        }
    }
    LaunchedEffect(started) {
        while (started && stream != null) {
            delay(10_000)
            // A pause in the foreground keeps HLS alive. Leaving the app should let the job expire.
            if (lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED) && (player.isPlaying || stream.transcode))
                report(Event.UPDATE)
        }
    }
    if (started) EpisodeOverlay(player, queue, prefs, surface.overlay, advance) {
        Controls(player, title, stream, options, paused, prefs, client, metadata, queue,
            advance.takeIf { queue.next != null }, { surface.overlay = it }, close) { next ->
            change(next, player.currentPosition, !player.playWhenReady)
        }
    }
}
