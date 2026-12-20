package io.turnal.lumen.tv

import java.io.ByteArrayInputStream
import java.io.IOException
import java.util.concurrent.TimeUnit
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class NativeReleaseTest {
    // SHA-256 of "abc".
    private val hash = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"

    private fun asset(name: String = NativeRelease.APK, state: String = "uploaded", size: Long = 3, digest: String = hash) =
        JSONObject().put("name", name).put("state", state).put("size", size).put("digest", digest)

    private fun release(tag: String, vararg assets: JSONObject, draft: Boolean = false, prerelease: Boolean = false) =
        JSONObject().put("tag_name", tag).put("draft", draft).put("prerelease", prerelease).put("assets", JSONArray(assets.toList()))

    private fun feed(vararg releases: JSONObject) = JSONArray(releases.toList())

    @Test fun parsesOnlyNativeTags() {
        assertEquals(14, NativeRelease.version("tv-native-14"))
        for (tag in listOf("tv-14", "v0.6.9", "tv-native-0", "tv-native-01", "tv-native-2-beta", "tv-native-2147483648",
            "tv-native-1/other", "TV-native-3", " tv-native-3")) assertEquals(tag, 0, NativeRelease.version(tag))
    }

    @Test fun picksHighestNewerPublishedNativeBuild() {
        val chosen = NativeRelease.select(feed(
            release("tv-native-3", asset()),
            release("tv-native-5", asset()),
            release("tv-native-4", asset()),
        ), installed = 2)!!
        assertEquals(5, chosen.code)
        assertEquals(3L, chosen.bytes)
        assertEquals(hash, chosen.digest)
        assertNull(NativeRelease.select(feed(release("tv-native-5", asset())), installed = 5))
    }

    @Test fun ignoresTheWebViewAppAndServerReleases() {
        val chosen = NativeRelease.select(feed(
            release("tv-9", asset("Lumen-TV.apk"), asset()),
            release("v0.7.0", asset()),
            release("tv-native-9", asset("Lumen-TV.apk")),
            release("tv-native-2", asset()),
        ), installed = 1)
        assertEquals(2, chosen!!.code)
    }

    @Test fun skipsUnpublishedOrIncompleteBuildsWithoutHidingOlderValidOnes() {
        val chosen = NativeRelease.select(feed(
            release("tv-native-9", asset(), draft = true),
            release("tv-native-8", asset(), prerelease = true),
            release("tv-native-7", asset(state = "new")),
            release("tv-native-6", asset(digest = "")),
            release("tv-native-5", asset(size = Release.LIMIT + 1L)),
            release("tv-native-4", asset(size = 0)),
            JSONObject().put("tag_name", "tv-native-10").put("assets", JSONArray().put(asset())), // flags missing
            release("tv-native-3", asset()),
        ), installed = 1)
        assertEquals(3, chosen!!.code)
    }

    @Test fun downloadsOnlyFromTheFixedRepositoryOverHttps() {
        val url = NativeRelease.download(7)
        assertEquals("https://github.com/${Release.REPO}/releases/download/tv-native-7/Lumen-TV-Native.apk", url.toString())
        assertTrue(Release.allowed(url))
    }

    @Test fun verifiesSizeAndDigestBeforeInstalling() {
        val release = NativeRelease.select(feed(release("tv-native-2", asset())), installed = 1)!!
        release.verify(ByteArrayInputStream("abc".toByteArray()))
        for (bad in listOf("abd", "ab", "abcd")) {
            assertThrows(IOException::class.java) { release.verify(ByteArrayInputStream(bad.toByteArray())) }
        }
    }

    private val key = byteArrayOf(1, 2, 3)
    private val installed = PackageFacts("io.turnal.lumen.tv.nativeapp", 4, listOf(key), debuggable = false)
    private fun candidate(pkg: String = installed.packageName, code: Long = 5, signers: List<ByteArray>? = listOf(key.copyOf()),
                          debuggable: Boolean = false) = PackageFacts(pkg, code, signers, debuggable)

    @Test fun acceptsOnlyTheSamePackageAtTheAdvertisedBuildAndSigner() {
        assertTrue(acceptsUpdate(installed, candidate(), 5))
        assertFalse(acceptsUpdate(installed, null, 5))
        assertFalse(acceptsUpdate(installed, candidate(pkg = "io.turnal.lumen.tv"), 5))
        assertFalse(acceptsUpdate(installed, candidate(code = 6), 5))
        assertFalse(acceptsUpdate(installed, candidate(code = 4), 4))
        assertFalse(acceptsUpdate(installed, candidate(code = 3), 3))
        assertFalse(acceptsUpdate(installed, candidate(signers = listOf(byteArrayOf(9))), 5))
        assertFalse(acceptsUpdate(installed, candidate(signers = listOf(key, byteArrayOf(9))), 5))
        assertFalse(acceptsUpdate(installed, candidate(signers = null), 5))
        assertFalse(acceptsUpdate(installed, candidate(signers = emptyList()), 5))
        assertFalse(acceptsUpdate(installed, candidate(debuggable = true), 5))
        assertFalse(acceptsUpdate(PackageFacts(installed.packageName, 4, null, false), candidate(), 5))
    }

    @Test fun checksDailyAndRetriesOutagesHourly() {
        val hour = TimeUnit.HOURS.toMillis(1)
        val now = TimeUnit.DAYS.toMillis(100)
        assertTrue(CheckSchedule.due(now, 0))
        assertFalse(CheckSchedule.due(now, now - 23 * hour))
        assertTrue(CheckSchedule.due(now, now - 24 * hour))
        assertTrue(CheckSchedule.due(now, now + hour)) // clock moved backwards
        for (outcome in listOf(CheckOutcome.UPDATE, CheckOutcome.CURRENT, CheckOutcome.REJECTED)) {
            val last = CheckSchedule.recorded(now, outcome)
            assertFalse(CheckSchedule.due(now + 23 * hour, last))
            assertTrue(CheckSchedule.due(now + 24 * hour, last))
        }
        val outage = CheckSchedule.recorded(now, CheckOutcome.UNREACHABLE)
        assertFalse(CheckSchedule.due(now + hour - 1, outage))
        assertTrue(CheckSchedule.due(now + hour, outage))
    }
}
