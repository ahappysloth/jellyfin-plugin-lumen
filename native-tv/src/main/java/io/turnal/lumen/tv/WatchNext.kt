package io.turnal.lumen.tv

import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.media.tv.TvContract.WatchNextPrograms as Programs
import android.net.Uri
import android.util.Log
import androidx.compose.runtime.*
import androidx.core.content.FileProvider
import java.io.File
import java.util.UUID
import kotlinx.coroutines.*
import okhttp3.Request

internal val LocalWatchNext = staticCompositionLocalOf<WatchNext?> { null }

internal fun resumeKey(intent: Intent): String? {
    val uri = intent.data ?: return null
    if (intent.action != Intent.ACTION_VIEW || uri.scheme != "lumen-native" || uri.host != "resume") return null
    return uri.pathSegments.singleOrNull()?.takeIf { it.matches(Regex("[a-f0-9-]{36}")) }
}

internal fun canContinue(at: Long, duration: Long) = duration > 0 && at in 1 until duration

internal fun Title.canSeedWatchNext(playing: Title?): Boolean =
    playing == null || (seriesId ?: id) != (playing.seriesId ?: playing.id)

// Shared across profile instances. A pending cleanup must survive removal of the old profile.
internal class LauncherGeneration {
    private val value = java.util.concurrent.atomic.AtomicLong()
    fun current() = value.get()
    fun invalidate() = value.incrementAndGet()
}

private val generation = LauncherGeneration()

// Serialize launcher edits across playback disposal, toggling the setting and switching accounts.
@OptIn(ExperimentalCoroutinesApi::class)
private val launcherScope = CoroutineScope(SupervisorJob() + Dispatchers.IO.limitedParallelism(1))

internal class WatchNext(private val context: Context, private val prefs: SharedPreferences, private val client: Jellyfin?) {
    private val state = context.getSharedPreferences("launcher", Context.MODE_PRIVATE)
    private var owner = generation.current()
    private val resolver = context.contentResolver
    private val artDir = File(context.cacheDir, "watch-next")
    var enabled by mutableStateOf(prefs.getBoolean("share", false))
        private set
    var unavailable by mutableStateOf(false)
        private set

    init {
        if (state.contains("cleanup")) {
            clear()
            owner = generation.current()
        }
    }

    fun toggle() {
        enabled = !enabled
        prefs.edit().putBoolean("share", enabled).apply()
        if (!enabled) clear() else owner = generation.current()
    }

    fun item(key: String) = if (enabled && owner == generation.current() && !state.contains("cleanup")) prefs.getString("link.$key", null) else null

    private fun write(block: () -> Unit) {
        launcherScope.launch {
            try {
                block()
                unavailable = false
            } catch (_: Exception) {
                unavailable = true
                Log.w("LumenTV", "Watch Next provider unavailable")
            }
        }
    }

    private fun rows(): Map<String, Uri> = buildMap {
        resolver.query(Programs.CONTENT_URI, arrayOf("_id", Programs.COLUMN_INTERNAL_PROVIDER_ID,
            Programs.COLUMN_PACKAGE_NAME), null, null, null)?.use { cursor ->
            while (cursor.moveToNext()) {
                if (cursor.getString(2) == context.packageName) {
                    val key = cursor.getString(1) ?: continue
                    put(key, ContentUris.withAppendedId(Programs.CONTENT_URI, cursor.getLong(0)))
                }
            }
        } ?: error("No launcher provider")
    }

    fun clear() {
        val cleanup = generation.invalidate()
        state.edit().putLong("cleanup", cleanup).apply()
        val editor = prefs.edit()
        prefs.all.keys.filter { it.startsWith("link.") || it.startsWith("slot.") }.forEach { editor.remove(it) }
        editor.apply()
        write {
            artDir.deleteRecursively()
            rows().values.forEach { resolver.delete(it, null, null) }
            if (generation.current() == cleanup) state.edit().remove("cleanup").apply()
        }
    }

    private fun poster(title: Title, key: String): Uri {
        val fallback = Uri.parse("android.resource://${context.packageName}/${R.drawable.lumen}")
        val client = client ?: return fallback
        val path = title.poster ?: title.backdrop ?: return fallback
        return runCatching {
            val home = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME)
                .resolveActivity(context.packageManager)?.packageName ?: return fallback
            val file = File(artDir, "$key.jpg")
            if (!file.exists()) {
                artDir.mkdirs()
                val request = Request.Builder().url(client.art(path, 360)).build()
                client.http.newCall(request).execute().use { response ->
                    if (!response.isSuccessful) return fallback
                    val bytes = response.peekBody(2_000_001).bytes()
                    if (bytes.size !in 1..2_000_000) return fallback
                    file.writeBytes(bytes)
                }
            }
            val uri = FileProvider.getUriForFile(context, "${context.packageName}.art", file)
            context.grantUriPermission(home, uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
            uri
        }.getOrDefault(fallback)
    }

    fun record(title: Title, at: Long, duration: Long, complete: Boolean, next: Title?) {
        if (!enabled || title.id == null || title.kind !in setOf("Episode", "Movie")) return
        val ticket = owner
        write {
            if (ticket != generation.current() || state.contains("cleanup")) return@write
            val existing = rows()
            val old = prefs.getString("slot.${title.seriesId ?: title.id}", null)
            val target = if (complete) next else title
            if (target == null || !complete && !canContinue(at, duration)) {
                if (old != null && item(old) == title.id && (complete || at == 0L)) {
                    existing[old]?.let { resolver.delete(it, null, null) }
                    prefs.edit().remove("link.$old").apply()
                    File(artDir, "$old.jpg").delete()
                }
                return@write
            }
            val key = old ?: UUID.randomUUID().toString()
            val id = target.id ?: return@write
            if (item(key) != id) File(artDir, "$key.jpg").delete()
            val launch = Intent(Intent.ACTION_VIEW, Uri.parse("lumen-native://resume/$key"), context, NativeActivity::class.java)
            val values = ContentValues().apply {
                put(Programs.COLUMN_INTERNAL_PROVIDER_ID, key)
                put(Programs.COLUMN_INTENT_URI, launch.toUri(Intent.URI_INTENT_SCHEME))
                put(Programs.COLUMN_TITLE, target.name)
                put(Programs.COLUMN_SHORT_DESCRIPTION, target.overview.take(250))
                put(Programs.COLUMN_POSTER_ART_URI, poster(target, key).toString())
                put(Programs.COLUMN_TYPE, if (target.kind == "Movie") Programs.TYPE_MOVIE else Programs.TYPE_TV_EPISODE)
                if (target.kind == "Episode") {
                    put(Programs.COLUMN_EPISODE_DISPLAY_NUMBER, target.number.toString())
                    put(Programs.COLUMN_SEASON_DISPLAY_NUMBER, target.seasonNumber.toString())
                    if (android.os.Build.VERSION.SDK_INT >= 29) put(Programs.COLUMN_SERIES_ID, key)
                }
                put(Programs.COLUMN_WATCH_NEXT_TYPE, if (complete) Programs.WATCH_NEXT_TYPE_NEXT else Programs.WATCH_NEXT_TYPE_CONTINUE)
                put(Programs.COLUMN_LAST_ENGAGEMENT_TIME_UTC_MILLIS, System.currentTimeMillis())
                put(Programs.COLUMN_LAST_PLAYBACK_POSITION_MILLIS, if (complete) 0L else at)
                put(Programs.COLUMN_DURATION_MILLIS, if (complete) target.durationMs else duration)
            }
            // The account can change while the poster is downloading.
            if (ticket != generation.current()) return@write
            val uri = existing[key]
            if (uri == null) checkNotNull(resolver.insert(Programs.CONTENT_URI, values))
            else check(resolver.update(uri, values, null, null) > 0)
            prefs.edit().putString("link.$key", id).putString("slot.${title.seriesId ?: title.id}", key).apply()
        }
    }
}
