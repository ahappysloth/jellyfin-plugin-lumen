package io.turnal.lumen.tv

import androidx.media3.common.PlaybackException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PlaybackDiagnosticsTest {
    private fun problem(next: NextStep = NextStep.NONE, mime: String? = "video/hevc", started: Boolean = false) =
        PlaybackProblem(ProblemKind.DECODER, "DECODER_INIT_FAILED", "DirectPlay", mime, "c2.vendor.hevc.decoder",
            !started, next)

    @Test fun tellsDecoderErrorsFromStreamErrors() {
        assertEquals(ProblemKind.DECODER, problemKind(PlaybackException.ERROR_CODE_DECODER_INIT_FAILED))
        assertEquals(ProblemKind.DECODER, problemKind(PlaybackException.ERROR_CODE_DECODING_FORMAT_UNSUPPORTED))
        assertEquals(ProblemKind.STREAM, problemKind(PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED))
        assertEquals(ProblemKind.FORMAT, problemKind(PlaybackException.ERROR_CODE_PARSING_CONTAINER_MALFORMED))
        assertEquals(ProblemKind.OTHER, problemKind(PlaybackException.ERROR_CODE_UNSPECIFIED))
    }

    @Test fun saysWhatWasTriedNext() {
        val direct = Options(audio = 2, sub = Track(4, "English", text = true))
        assertEquals(NextStep.CONVERT_AUDIO, nextStep(direct, direct.copy(convertAudio = true)))
        assertEquals(NextStep.CONVERT_VIDEO, nextStep(direct, direct.copy(fallback = true)))
        assertEquals(NextStep.CONVERT_VIDEO,
            nextStep(direct.copy(convertAudio = true), direct.copy(fallback = true)))
        assertEquals(NextStep.NONE, nextStep(direct.copy(fallback = true), null))
    }

    @Test fun namesTheDecoderAndLeavesOutTheStreamAddress() {
        val secret = "https://media.example/videos/1/stream?api_key=secret"
        val error = IllegalStateException(secret, RuntimeException(secret))
        val problem = playerProblem(PlaybackException.ERROR_CODE_DECODER_INIT_FAILED, error, null, "video/hevc", false, NextStep.CONVERT_VIDEO)
        assertEquals("This device’s decoder failed (DECODER_INIT_FAILED)", problem.summary)
        assertTrue(problem.details, problem.details.endsWith("before the first frame"))
        assertFalse(problem.toString(), problem.toString().contains("secret") || problem.toString().contains("example"))
        assertNull(playerProblem(null, error, null, secret, true, NextStep.NONE).codec)
    }

    @Test fun reportsAMissingRendererWithoutAnError() {
        val problem = playerProblem(null, null, null, null, false, NextStep.CONVERT_AUDIO)
        assertEquals("This device has no decoder for a track", problem.summary)
        assertEquals("before the first frame", problem.details)
    }

    @Test fun keepsTheLastFewProblemsForPlaybackInfo() {
        val log = PlaybackLog()
        assertTrue(log.rows().isEmpty())
        repeat(7) { log.add(problem()) }
        log.add(problem(NextStep.CONVERT_VIDEO))
        assertEquals(5, log.problems.size)
        assertEquals(listOf("Problem" to "This device’s decoder failed (DECODER_INIT_FAILED)",
            "Result" to "Asked Jellyfin to convert the video. Playback continued."), log.rows())
    }

    @Test fun tellsTheServerWhatFailedAndHowItEnded() {
        val log = PlaybackLog()
        log.add(problem(NextStep.CONVERT_VIDEO).copy(positionMs = 65_400, beforeFirstFrame = false))
        val first = log.report("item", "SHIELD", "retrying")
        val second = log.report("item", "SHIELD", "recovered")
        assertEquals(first.getString("Id"), second.getString("Id"))
        assertEquals("recovered", second.getString("Outcome"))
        val failure = second.getJSONArray("Failures").getJSONObject(0)
        assertEquals("decoder", failure.getString("Kind"))
        assertEquals("DECODER_INIT_FAILED", failure.getString("Code"))
        assertEquals("c2.vendor.hevc.decoder", failure.getString("Decoder"))
        assertEquals(65, failure.getInt("Position"))
        assertFalse(failure.getBoolean("AtStart"))
    }

    @Test fun sendsReportsInOrderAndFinishesThemAfterPlaybackMovesOn() = runBlocking {
        val log = PlaybackLog()
        val answer = CompletableDeferred<Unit>()
        val sent = mutableListOf<String>()
        val retrying = launch { log.send { answer.await(); sent += "retrying" } }
        yield()
        retrying.cancel()
        val recovered = launch { log.send { sent += "recovered" } }
        yield()
        recovered.cancel()
        yield()
        assertEquals(emptyList<String>(), sent)
        answer.complete(Unit)
        retrying.join()
        recovered.join()
        assertEquals(listOf("retrying", "recovered"), sent)
    }

    @Test fun keepsTheDotOnlyInH264AndItsKin() {
        fun sent(mime: String) = PlaybackLog().apply { add(problem(mime = mime)) }.report("item", "SHIELD", "retrying")
            .getJSONArray("Failures").getJSONObject(0)
        assertEquals("H.264", sent("video/avc").getString("Video"))
        assertFalse(sent("audio/vnd.x.y").getString("Audio").contains('.'))
    }

    @Test fun namesTheDeviceInCharactersTheServerAccepts() {
        assertEquals("SHIELD Android TV, Lumen TV on Android 11", deviceName("SHIELD Android TV", "11"))
        assertEquals("Box 4K   x, Lumen TV on Android 14", deviceName("Box 4K™/\nx".replace("\n", " "), "14"))
        assertEquals("Box 4 1, Lumen TV on Android 8.1.0", deviceName("Box 4.1", "8.1.0"))
        assertEquals("Lumen TV on Android", deviceName(null, null))
    }
}
