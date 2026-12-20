package io.turnal.lumen.tv

import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.ForwardingExtractor
import androidx.media3.extractor.ForwardingExtractorOutput
import androidx.media3.extractor.ForwardingSeekMap
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.mkv.MatroskaExtractor
import androidx.media3.extractor.text.DefaultSubtitleParserFactory

// A Matroska cue may land after the keyframe needed for this resume. Media3 reads from
// the returned byte offset but still discards decoded samples before the original time.
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal class ResumeExtractor(private val targetUs: Long) :
    ForwardingExtractor(MatroskaExtractor(DefaultSubtitleParserFactory())) {
    override fun init(output: ExtractorOutput) {
        super.init(object : ForwardingExtractorOutput(output) {
            override fun seekMap(seekMap: SeekMap) = super.seekMap(ResumeSeekMap(seekMap, targetUs))
        })
    }
}

@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
internal class ResumeSeekMap(source: SeekMap, private val targetUs: Long) : ForwardingSeekMap(source) {
    override fun getSeekPoints(timeUs: Long): SeekMap.SeekPoints {
        val points = super.getSeekPoints(timeUs)
        if (timeUs != targetUs || !isSeekable || points.first.timeUs <= 0) return points
        // Look back at least one cue, allowing for multiple non-video cues in a single GOP.
        val earlier = minOf(points.first.timeUs - 1, timeUs - 5_000_000).coerceAtLeast(0)
        return super.getSeekPoints(earlier)
    }
}
