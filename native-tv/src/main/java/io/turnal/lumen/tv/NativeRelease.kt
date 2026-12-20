package io.turnal.lumen.tv

import java.net.URI
import java.util.concurrent.TimeUnit
import org.json.JSONArray

/**
 * Lumen Native publishes as `tv-native-<versionCode>` with its own asset name, so neither app can pick up the
 * other's APK: the WebView app accepts only `tv-<n>` and `Lumen-TV.apk`. Size, digest, host and download limits
 * reuse the WebView updater's [Release] and [GitHub].
 */
internal object NativeRelease {
    const val TAG = "tv-native-"
    const val APK = "Lumen-TV-Native.apk"
    private val tag = Regex("tv-native-[1-9][0-9]{0,9}")

    fun version(name: String): Int =
        if (!tag.matches(name)) 0 else name.removePrefix(TAG).toIntOrNull() ?: 0

    fun latest(installed: Long): Release? {
        val json = java.io.ByteArrayOutputStream()
        GitHub.fetch(URI.create(RELEASES), json, 2L * 1024 * 1024)
        return select(JSONArray(json.toString("UTF-8")), installed)
    }

    /** The highest newer, published, completely uploaded native build. A broken entry never hides a valid one. */
    fun select(releases: JSONArray, installed: Long): Release? {
        var best: Release? = null
        for (i in 0 until releases.length()) {
            val entry = releases.optJSONObject(i) ?: continue
            val code = version(entry.optString("tag_name"))
            if (code <= installed || (best != null && code <= best.code)
                || entry.optBoolean("draft", true) || entry.optBoolean("prerelease", true)) continue
            val assets = entry.optJSONArray("assets") ?: continue
            for (j in 0 until assets.length()) {
                val asset = assets.optJSONObject(j) ?: continue
                if (asset.optString("name") != APK || asset.optString("state") != "uploaded") continue
                best = runCatching { Release(code, asset.optLong("size"), asset.optString("digest")) }.getOrNull() ?: best
            }
        }
        return best
    }

    fun download(code: Int): URI = URI.create("https://github.com/${Release.REPO}/releases/download/$TAG$code/$APK")

    private const val RELEASES = "https://api.github.com/repos/${Release.REPO}/releases?per_page=100"
}

/** What Android reports about an APK, reduced to the facts the updater compares. */
internal class PackageFacts(val packageName: String, val versionCode: Long, val signers: List<ByteArray>?,
                            val debuggable: Boolean)

/**
 * Only the same package, at exactly the advertised newer build, signed by the one certificate of the installed app,
 * reaches Android's installer. Debug and benchmark builds are signed with the debug key, so they can never accept a
 * release and a release never accepts them.
 */
internal fun acceptsUpdate(installed: PackageFacts, candidate: PackageFacts?, code: Int): Boolean {
    if (candidate == null || candidate.packageName != installed.packageName || candidate.debuggable) return false
    if (candidate.versionCode != code.toLong() || code <= installed.versionCode) return false
    val current = installed.signers
    val next = candidate.signers
    return current != null && next != null && current.size == 1 && next.size == 1 && current[0].contentEquals(next[0])
}

internal enum class CheckOutcome { UPDATE, CURRENT, REJECTED, UNREACHABLE }

internal object CheckSchedule {
    private val DAY = TimeUnit.DAYS.toMillis(1)
    private val OUTAGE_BACKOFF = TimeUnit.HOURS.toMillis(23)

    /** A clock moved backwards also counts as due, so a wrong date can't block checks for days. */
    fun due(now: Long, last: Long): Boolean = now - last !in 0 until DAY

    /** Retry outages in an hour, but don't download a rejected build again until tomorrow. */
    fun recorded(now: Long, outcome: CheckOutcome): Long =
        if (outcome == CheckOutcome.UNREACHABLE) now - OUTAGE_BACKOFF else now
}
