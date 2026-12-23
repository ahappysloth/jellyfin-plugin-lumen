package io.turnal.lumen.tv

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import android.os.Build
import android.os.SystemClock
import android.util.Log
import androidx.media3.common.C
import androidx.media3.common.MimeTypes
import androidx.media3.common.Tracks
import androidx.media3.common.TrackSelectionOverride
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull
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
import androidx.media3.exoplayer.ExoPlaybackException
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.exoplayer.video.VideoFrameMetadataListener
import androidx.media3.extractor.ExtractorsFactory
import androidx.media3.ui.PlayerView
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException

internal data class PlayTarget(val title: Title, val fromStart: Boolean = false)

// Media3 can signal a decoded still while buffering, or become ready before the surface is painted.
// Keep the playback clock stopped until both signals belong to this attempt.
internal class PlaybackStartup(paused: Boolean, val preroll: Boolean = false) {
    // Written by the video renderer before Media3 posts onRenderedFirstFrame to the main thread.
    @Volatile var lateMatroskaFrame = false
        private set

    @androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
    fun firstTimestamp(deltaMs: Long, container: String?) {
        lateMatroskaFrame = container == MimeTypes.VIDEO_MATROSKA && deltaMs > 250
    }

    private var rendered = false
    private var ready = false
    var stayPaused = paused
        private set

    fun earlierCue() = if (lateMatroskaFrame && !preroll) PlaybackStartup(stayPaused, preroll = true) else null
    fun pause() { stayPaused = true }
    fun frame() { rendered = true }
    fun ready(value: Boolean) { ready = value }
    val canStart get() = ready && rendered
}

private class PlaybackSurface(val player: ExoPlayer) {
    var playing by mutableStateOf(false)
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
    val renderers = remember {
        // Don't let the audio clock run ahead while a replacement video decoder joins playback.
        CaptionRenderers(context).apply { setAllowedVideoJoiningTimeMs(0) }
    }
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
            }
        }, update = {
            it.keepScreenOn = surface.playing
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
    // Freeze defaults for this viewing session so returning from the launcher never interrupts playback.
    val libraryItem = client != null && title?.id != null && !clip
    var defaults by remember(client) { mutableStateOf(client?.trackDefaults) }
    var resolvedDefaults by remember(client) { mutableStateOf(false) }
    LaunchedEffect(client) {
        if (client != null && original.kind != "Trailer") defaults = client.playbackDefaults()
        resolvedDefaults = true
    }
    var pendingTracks by remember { mutableStateOf<Options?>(null) }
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
    val needTracks = needsTrackMetadata(libraryItem, defaults,
        series != null && storage?.contains("audio.$series") == true,
        series != null && storage?.contains("sub.$series") == true)
    // Optional metadata can arrive after playback starts. Never change tracks underneath a playing item.
    var skipMetadata by remember(title) { mutableStateOf(false) }
    LaunchedEffect(title, needTracks) {
        if (needTracks && metadata == null)
            skipMetadata = withTimeoutOrNull(1500) { snapshotFlow { metadata }.filterNotNull().first() } == null
    }
    fun episodeOptions(data: org.json.JSONObject?, quality: Quality): Options {
        if (!needTracks || data == null) return Options(quality)
        val audio = series?.let { storage?.getString("audio.$it", null) }
        val subtitle = series?.let { storage?.getString("sub.$it", null) }
        return initialTracks(data, defaults, audio, subtitle).copy(quality = quality)
    }
    val options = selected ?: episodeOptions(if (skipMetadata) null else metadata, preloaded?.quality ?: Quality.AUTO)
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
    var log by remember(title) { mutableStateOf(PlaybackLog()) }
    var attempt by remember { mutableIntStateOf(0) }
    if (libraryItem && (!resolvedDefaults || (needTracks && selected == null && metadata == null && !skipMetadata))) {
        PlaybackLoading(original, client)
        return
    }
    key(options, attempt) {
        val startedState = remember { mutableStateOf(false) }
        val startedAt = remember { SystemClock.elapsedRealtime() }
        val ready = remember {
            if (attempt == 0 && selected == null)
                preloaded?.prepared?.usable(title?.id, options, SystemClock.elapsedRealtime()) else null
        }
        var stream by remember { mutableStateOf(ready) }
        LaunchedEffect(startedState.value) {
            val previous = pendingTracks ?: return@LaunchedEffect
            val source = stream ?: return@LaunchedEffect
            if (startedState.value && series != null) {
                storage?.saveTracks(series, source, previous, options)
                pendingTracks = null
            }
        }
        LaunchedEffect(title) {
            if (title != null && client != null && !clip) try {
                val source = ready ?: client.negotiate(requireNotNull(title.id), options)
                if (ready != null) Log.i("LumenTV", "Using prepared episode")
                stream = source
                selected = options
                queue.markers = optionalSection { client.request("MediaSegments/${source.sourceId}").segments() }.orEmpty()
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) {
                val retry = if (options.convertAudio && !options.convertVideo)
                    options.copy(fallback = true, convertAudio = false) else null
                log.add(PlaybackProblem(ProblemKind.SERVER, null, null, null, null, true, nextStep(options, retry), position))
                if (retry != null) selected = retry else failure = true
            }
        }
        // For the settings page's Playback tab. An older Lumen, or none, has nowhere to put it.
        LaunchedEffect(log.problems, startedState.value, failure) {
            val id = title?.id
            if (log.problems.isEmpty() || client == null || clip || id == null) return@LaunchedEffect
            if (log.recovered === log.problems) return@LaunchedEffect
            val outcome = when {
                failure -> "notRetried"
                startedState.value -> "recovered"
                else -> "retrying"
            }
            if (outcome == "recovered") log.recovered = log.problems
            val body = log.report(id, deviceName(Build.MODEL, Build.VERSION.RELEASE), outcome)
            log.send { optionalSection { client.fetch("Lumen/PlaybackProblems", body, timeoutSeconds = 30) {} } }
        }
        when {
            failure -> Welcome {
                Heading("Playback unavailable")
                Text("Try again or check Jellyfin’s transcoding settings.", color = Muted)
                // The last streams that were tried, so a photo of the screen says what happened.
                log.problems.takeLast(3).forEach { problem ->
                    Text(problem.summary)
                    Text(listOf(problem.details, problem.next.label).filter { it.isNotBlank() }.joinToString(" · "), color = Muted)
                }
                Row(horizontalArrangement = Arrangement.spacedBy(18.dp)) {
                    Action("Back", first = true, click = close)
                    Action("Retry") {
                        pendingTracks = null
                        log = PlaybackLog()
                        selected = Options()
                        failure = false
                        attempt++
                    }
                }
            }
            title != null && (client == null || clip || stream != null) ->
                Video(surface, title, client, stream, options, position, paused, startedAt, startedState,
                    prefs, queue, metadata, log, ready != null, ::advance, close) { choice, at, stopped ->
                    if (choice != null && series != null && (choice.audio != options.audio || choice.sub != options.sub))
                        pendingTracks = options
                    position = at
                    paused = stopped
                    // A prepared URL may expire or refer to a file that changed. Retry fresh once.
                    if (ready != null && !startedState.value && choice == null) {
                        selected = options
                        attempt++
                    } else if (choice == null) failure = true else selected = choice
                }
        }
        // One continuous overlay across episode lookup, negotiation and decoder startup.
        if (!failure && !startedState.value) PlaybackLoading(original, client, transition = preloaded != null)
    }
}

@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
@Composable
private fun Video(surface: PlaybackSurface, title: Title, client: Jellyfin?, stream: Stream?, options: Options, start: Long,
                  paused: Boolean, startedAt: Long, startedState: MutableState<Boolean>,
                  prefs: PlayerPreferences, queue: EpisodeQueue, metadata: org.json.JSONObject?, log: PlaybackLog, prepared: Boolean,
                  advance: () -> Unit, close: () -> Unit, change: (Options?, Long, Boolean) -> Unit) {
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val player = surface.player
    if (stream == null && title.kind == "Trailer") {
        val level = LocalPreviewSound.current.level
        SideEffect { player.volume = level }
    }
    val currentAdvance by rememberUpdatedState(advance)
    val watchNext = LocalWatchNext.current
    var started by startedState
    val (startup, restart) = remember { mutableStateOf(PlaybackStartup(paused)) }
    var failed by remember(startup) { mutableStateOf(false) }
    var ended by remember { mutableStateOf(false) }
    fun report(event: Event) {
        if (started && stream != null && client != null) {
            val complete = ended || (queue.advance && queue.credits)
            val at = if (complete && player.duration > 0) player.duration else player.currentPosition
            client.report(stream, event, at, !player.playWhenReady, failed)
            if (event == Event.STOP || !player.playWhenReady) client.savePosition(stream.itemId, if (complete) 0L else at)
            if (!failed && (event == Event.STOP || !player.playWhenReady))
                watchNext?.record(title, at, player.duration, complete, queue.next)
        }
    }
    if (start > 0 && stream?.transcode == false) key(startup) {
        ResumeFrames(player, start, startedAt, startup, started)
    }
    DisposableEffect(player, lifecycle, startup) {
        val listener = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_PAUSE) {
                startup.pause()
                player.pause()
            }
        }
        lifecycle.addObserver(listener)
        val timing = object : AnalyticsListener {
            private var loggedAudio = false
            override fun onAudioPositionAdvancing(eventTime: AnalyticsListener.EventTime, playoutStartSystemTimeMs: Long) {
                if (loggedAudio) return
                loggedAudio = true
                Log.i("LumenTV", "Audio advancing ${SystemClock.elapsedRealtime() - startedAt}ms")
            }
        }
        val events = object : Player.Listener {
            private fun startIfReady() {
                if (started || failed || !startup.canStart) return
                if (!startup.stayPaused && lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) player.play()
                started = true
                Log.i("LumenTV", "Playback ready ${SystemClock.elapsedRealtime() - startedAt}ms")
                report(Event.START)
            }
            override fun onRenderedFirstFrame() {
                if (started || failed) return
                Log.i("LumenTV", "First frame ${SystemClock.elapsedRealtime() - startedAt}ms, " +
                    when { stream == null && client != null -> "trailer"; stream == null -> "offline"; stream.transcode -> "HLS"; else -> "direct" })
                // A gap that persists after preroll may be in the file itself. Keep direct play
                // available even when the server cannot transcode, without skipping any dialogue.
                startup.earlierCue()?.let { next ->
                    Log.i("LumenTV", "Retrying resume from an earlier Matroska cue")
                    failed = true
                    restart(next)
                    return
                }
                startup.frame()
                startIfReady()
            }
            override fun onPlayerError(error: PlaybackException) = retry(error.errorCodeName, error)
            private fun retry(reason: String, error: PlaybackException? = null, videoSelected: Boolean = false) {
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
                // A prepared stream that never started is asked for again (PlayOne).
                val next = if (retry == null && prepared && !started) NextStep.REFRESH else nextStep(options, retry)
                // Media3 has let go of the video's format by the time it reports an error, which carries its own. A missing renderer
                // has no error, and the video's format would be the wrong track's.
                val format = error?.let { (it as? ExoPlaybackException)?.rendererFormat ?: player.videoFormat }
                log.add(playerProblem(error?.errorCode, error, stream, format?.sampleMimeType, started, next,
                    if (started) player.currentPosition else start))
                change(retry, if (started) player.currentPosition else start,
                    if (started) !player.playWhenReady else startup.stayPaused)
            }
            override fun onIsPlayingChanged(isPlaying: Boolean) { surface.playing = isPlaying }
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
                if (state == Player.STATE_READY) {
                    val tracks = player.currentTracks
                    val audio = tracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }
                        .flatMap { group -> (0 until group.length).map { group.isTrackSelected(it) } }
                    // Full-screen trailers have no negotiated stream but still need a video track.
                    val expected = if (stream == null || stream.transcode) -1
                        else stream.audio.indexOfFirst { it.index == stream.audioIndex }
                    val video = tracks.isTypeSelected(C.TRACK_TYPE_VIDEO)
                    if (missingRenderer(video, !stream?.audio.isNullOrEmpty(), audio, expected))
                        retry("Missing playback track", videoSelected = video)
                }
                startup.ready(state == Player.STATE_READY)
                startIfReady()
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
        player.pause()
        if (startup.preroll) {
            val data = OkHttpDataSource.Factory(requireNotNull(client).http)
            val extractors = ExtractorsFactory { arrayOf(ResumeExtractor(start * 1000)) }
            val source = DefaultMediaSourceFactory(data, extractors).createMediaSource(media.build())
            player.setMediaSource(source, start)
        } else player.setMediaItem(media.build(), start)
        player.addAnalyticsListener(timing)
        player.addListener(events)
        player.prepare()
        onDispose {
            report(Event.STOP)
            lifecycle.removeObserver(listener)
            player.removeListener(events)
            player.removeAnalyticsListener(timing)
            player.pause()
            if (!queue.advance) player.stop()
            surface.playing = false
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
        Controls(player, title, stream, options, !player.playWhenReady, prefs, client, metadata, queue, log,
            advance.takeIf { queue.next != null }, { surface.overlay = it }, close) { next ->
            change(next, player.currentPosition, !player.playWhenReady)
        }
    }
}

// Compare timestamps to the requested point without logging the title or absolute position.
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
@Composable
private fun ResumeFrames(player: ExoPlayer, start: Long, startedAt: Long, startup: PlaybackStartup, started: Boolean) {
    val trace = BuildConfig.BUILD_TYPE == "benchmark"
    var tracing by remember { mutableStateOf(true) }
    if (tracing) DisposableEffect(player) {
        var frames = 0
        val listener = VideoFrameMetadataListener { ptsUs, releaseNs, format, _ ->
            // Playback thread. Avoid calling back into the player here.
            if (++frames == 1) startup.firstTimestamp(ptsUs / 1000 - start, format.containerMimeType)
            if (trace && frames <= 4) {
                Log.i("LumenTV", "Resume frame $frames at ${SystemClock.elapsedRealtime() - startedAt}ms, " +
                    "media delta ${ptsUs / 1000 - start}ms, release in ${(releaseNs - System.nanoTime()) / 1_000_000}ms")
            }
            if (!trace || frames == 4) tracing = false
        }
        player.setVideoFrameMetadataListener(listener)
        onDispose { player.clearVideoFrameMetadataListener(listener) }
    }
    if (trace && started) LaunchedEffect(player) {
        for (interval in listOf(300L, 700L, 1500L, 2500L)) {
            delay(interval)
            val counters = player.videoDecoderCounters ?: break
            counters.ensureUpdated()
            Log.i("LumenTV", "Resume sample at ${SystemClock.elapsedRealtime() - startedAt}ms, " +
                "clock delta ${player.currentPosition - start}ms, buffered ${player.totalBufferedDuration}ms, " +
                "playing ${player.isPlaying}, queued ${counters.queuedInputBufferCount}, " +
                "rendered ${counters.renderedOutputBufferCount}, skipped ${counters.skippedOutputBufferCount}, " +
                "dropped ${counters.droppedBufferCount}")
        }
    }
}
