package io.turnal.lumen.tv

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.media3.common.PlaybackException
import androidx.media3.exoplayer.mediacodec.MediaCodecRenderer
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject

/** [report] is the kind's name in a report to the server (PlaybackProblems.cs). */
internal enum class ProblemKind(val label: String, val report: String) {
    DECODER("This device’s decoder failed", "decoder"),
    TRACK("This device has no decoder for a track", "track"),
    STREAM("The stream could not be downloaded", "network"),
    FORMAT("The file could not be read", "format"),
    SERVER("Jellyfin could not prepare a stream", "server"),
    OTHER("The player reported an error", "player"),
}

internal enum class NextStep(val label: String) {
    CONVERT_AUDIO("Asked Jellyfin to convert the audio"),
    CONVERT_VIDEO("Asked Jellyfin to convert the video"),
    REFRESH("Asked Jellyfin for a new stream"),
    NONE("No further stream was tried"),
}

/**
 * One failure and what followed it. Only enums, Media3's constant error names and codec names: never an exception's
 * message, which can hold the stream's address.
 */
internal data class PlaybackProblem(val kind: ProblemKind, val code: String?, val method: String?,
                                    val codec: String?, val decoder: String?, val beforeFirstFrame: Boolean,
                                    val next: NextStep, val positionMs: Long = 0) {
    val summary get() = kind.label + if (code == null) "" else " ($code)"
    val details get() = listOfNotNull(when (method) { "DirectPlay" -> "Direct play"; "Transcode" -> "Transcoding (HLS)"; else -> null }, codec?.let(::codecLabel)?.takeIf { it.isNotBlank() }, decoder,
        "before the first frame".takeIf { beforeFirstFrame }).joinToString(" · ")
}

/** Failures of the title being played, oldest first. The server is told of each, and how it ended ([report]). */
internal class PlaybackLog {
    /** The failures the server knows playback got past: a change of track since says nothing new about them. */
    var recovered: List<PlaybackProblem>? = null
    private val sending = Mutex()
    private val id = java.util.UUID.randomUUID().toString()
    var problems by mutableStateOf(emptyList<PlaybackProblem>())
        private set

    fun add(problem: PlaybackProblem) { problems = (problems + problem).takeLast(5) }

    /**
     * One report at a time, in order: the server keeps what it hears last. Each is finished even when playback has moved
     * on, since it may be the one that says how it ended.
     */
    suspend fun send(post: suspend () -> Unit) = withContext(NonCancellable) { sending.withLock { post() } }

    /** The body of POST Lumen/PlaybackProblems: the server adds the time, the user and the title. */
    fun report(itemId: String, device: String, outcome: String) = JSONObject()
        .put("Id", id).put("ItemId", itemId).put("Device", device).put("Outcome", outcome)
        .put("Failures", JSONArray(problems.map { problem ->
            JSONObject().put("Kind", problem.kind.report).put("Code", problem.code)
                .put("Position", problem.positionMs / 1000).put("AtStart", problem.beforeFirstFrame).put("Count", 1)
                .put("Method", problem.method)
                .put(if (problem.codec?.startsWith("audio/") == true) "Audio" else "Video", problem.codec?.let(::codecLabel)?.replace(Regex("\\.(?!26\\d)"), "-")).put("Decoder", problem.decoder)
        }))

    /** Rows for the playback info panel, which only opens once something plays. */
    fun rows(): List<Pair<String, String>> {
        val last = problems.lastOrNull() ?: return emptyList()
        return listOf("Problem" to last.summary, "Result" to "${last.next.label}. Playback continued.")
    }
}

/** "SHIELD Android TV, Lumen TV on Android 11", in the characters the server accepts. */
internal fun deviceName(model: String?, release: String?) =
    "${model.orEmpty().replace('.', ' ')}, Lumen TV on Android ${release.orEmpty()}".replace(Regex("[^A-Za-z0-9 ,.+()_-]"), " ").trim(' ', ',').take(80)

internal fun problemKind(code: Int) = when (code) {
    in 4000..4999 -> ProblemKind.DECODER
    in 3000..3999 -> ProblemKind.FORMAT
    in 2000..2999 -> ProblemKind.STREAM
    else -> ProblemKind.OTHER
}

private fun safeName(value: String?) = value?.takeIf { Regex("[A-Za-z0-9._+-]{1,64}").matches(it) }

/** The decoder that wouldn't start, e.g. `c2.vendor.hevc.decoder`, when Media3 names one. */
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal fun failedDecoder(error: Throwable?): String? {
    var cause = error
    repeat(5) {
        (cause as? MediaCodecRenderer.DecoderInitializationException)?.let { return safeName(it.codecInfo?.name) }
        cause = cause?.cause
    }
    return null
}

internal fun nextStep(current: Options, retry: Options?) = when {
    retry == null -> NextStep.NONE
    retry.convertVideo && !current.convertVideo -> NextStep.CONVERT_VIDEO
    retry.convertAudio && !current.convertAudio -> NextStep.CONVERT_AUDIO
    else -> NextStep.REFRESH
}

/** [code] is Media3's error code, or null when it became ready without a renderer for one of the tracks. */
internal fun playerProblem(code: Int?, error: Throwable?, stream: Stream?, mime: String?, started: Boolean,
                           next: NextStep, positionMs: Long = 0) = PlaybackProblem(
    if (code == null) ProblemKind.TRACK else problemKind(code),
    code?.let { PlaybackException.getErrorCodeName(it).removePrefix("ERROR_CODE_") },
    stream?.let { if (it.transcode) "Transcode" else "DirectPlay" },
    mime?.takeIf { Regex("(video|audio)/[A-Za-z0-9.+-]{1,40}").matches(it) }, failedDecoder(error), !started, next, positionMs)
