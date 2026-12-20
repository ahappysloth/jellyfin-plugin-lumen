package io.turnal.lumen.tv

import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.delay
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject

internal class ServerError(val status: Int) : IOException()

internal fun baseAddress(input: String) = Server(input).web.toString().removeSuffix("/web/")

internal class Jellyfin(
    val base: String,
    device: String,
    token: String? = null,
) {
    var trackDefaults: TrackDefaults? = null
    private val defaultsLock = Mutex()
    private var profileLoaded = false

    // Share a foreground refresh with a cold launcher start. A canceled read leaves the next caller free to retry.
    suspend fun playbackDefaults(refresh: Boolean = false): TrackDefaults? = defaultsLock.withLock {
        if (refresh || !profileLoaded) {
            val previous = trackDefaults
            try {
                val fresh = readDefaults()
                if (trackDefaults === previous) trackDefaults = fresh
                profileLoaded = true
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: Exception) {
                // Older plugins use local series preferences. A temporary failure must not revive stale picks.
                if ((error as? ServerError)?.status == 404) profileLoaded = true
                else {
                    profileLoaded = false
                    if (trackDefaults == null) trackDefaults = TrackDefaults("default", "off", false)
                }
            }
        }
        trackDefaults
    }

    private val positions = androidx.compose.runtime.mutableStateMapOf<String, Long>()
    private val pendingStops = java.util.concurrent.ConcurrentHashMap<String, CompletableDeferred<Unit>>()
    private val unsynced = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()
    fun resumePosition(title: Title) = title.id?.let { positions[it] } ?: title.positionMs
    fun savePosition(id: String, ms: Long) { positions[id] = ms }
    fun stopping(stream: Stream) = CompletableDeferred<Unit>().also { pendingStops[stream.session] = it }
    fun stopped(stream: Stream, pending: CompletableDeferred<Unit>, delivered: Boolean) {
        // A failed report leaves the local position authoritative until a later report succeeds.
        if (delivered) unsynced.remove(stream.itemId) else unsynced.add(stream.itemId)
        pendingStops.remove(stream.session, pending)
        pending.complete(Unit)
    }

    // A completed episode changes Next Up as well as its own position. Wait for all queued stops.
    suspend fun awaitStops() {
        for (stop in pendingStops.values) stop.await()
    }

    // A details request racing the final report can still contain the previous position.
    fun reconcile(title: Title) {
        val id = title.id ?: return
        if (id in positions && id !in unsynced && pendingStops.isEmpty()) positions[id] = title.positionMs
    }

    private val auth = "MediaBrowser Client=\"Lumen Native\", Device=\"Android TV\", DeviceId=\"$device\", Version=\"${BuildConfig.VERSION_NAME}\"" +
        (token?.let { ", Token=\"$it\"" } ?: "")

    // Artwork and playback use this same client. Never forward credentials to a redirect or playlist host.
    val http = OkHttpClient.Builder().followRedirects(false).followSslRedirects(false)
        .addInterceptor { chain ->
            val request = chain.request()
            if (!request.url.toString().startsWith("$base/")) throw IOException()
            chain.proceed(request.newBuilder().header("Authorization", auth).build())
        }.build()

    internal suspend fun request(path: String, body: JSONObject? = null) =
        fetch(path, body) { JSONObject(it) }

    internal suspend fun <T> fetch(path: String, body: JSONObject? = null, timeoutSeconds: Long = 0,
                                   parse: (String) -> T) = withContext(Dispatchers.IO) {
        val request = Request.Builder().url("$base/$path")
        if (body != null) request.post(body.toString().toRequestBody("application/json".toMediaType()))
        val call = http.newCall(request.build())
        if (timeoutSeconds > 0) call.timeout().timeout(timeoutSeconds, TimeUnit.SECONDS)
        call.execute().use { response ->
            if (!response.isSuccessful) throw ServerError(response.code)
            parse(response.body!!.string())
        }
    }

    // Removing an offline profile must still work even when Jellyfin cannot end the session.
    fun logout() {
        val call = Request.Builder().url("$base/Sessions/Logout").post(ByteArray(0).toRequestBody()).build()
        http.newCall(call).enqueue(object : okhttp3.Callback {
            override fun onFailure(call: okhttp3.Call, e: IOException) = Unit
            override fun onResponse(call: okhttp3.Call, response: okhttp3.Response) = response.close()
        })
    }

    private var catalogEnabled: Boolean? = null
    suspend fun requestsEnabled() = catalogEnabled ?: request("Lumen/Requests/Status").optBoolean("Enabled")
        .also { catalogEnabled = it }

    suspend fun setFlag(id: String, favorite: Boolean, enabled: Boolean) = withContext(Dispatchers.IO) {
        val path = if (favorite) "UserFavoriteItems" else "UserPlayedItems"
        val builder = Request.Builder().url("$base/$path/$id")
        if (enabled) builder.post(ByteArray(0).toRequestBody()) else builder.delete()
        http.newCall(builder.build()).execute().use {
            if (!it.isSuccessful) throw ServerError(it.code)
            if (!favorite) unsynced.remove(id)
        }
    }

    suspend fun signIn(showCode: (String) -> Unit): String {
        val challenge = request("QuickConnect/Initiate", JSONObject())
        val secret = challenge.getString("Secret")
        showCode(challenge.getString("Code"))
        val poll = "$base/QuickConnect/Connect".toHttpUrl().newBuilder()
            .addQueryParameter("secret", secret).build().toString().removePrefix("$base/")
        repeat(60) {
            delay(3000)
            if (request(poll).optBoolean("Authenticated")) {
                // Once exchange begins, deliver the result to the caller even if Back cancels sign-in.
                // The caller needs ownership of the session to log out before leaving.
                return withContext(NonCancellable) {
                    request("Users/AuthenticateWithQuickConnect", JSONObject().put("Secret", secret))
                        .getString("AccessToken").also { require(it.isNotBlank()) }
                }
            }
        }
        throw ServerError(408)
    }

    suspend fun homeData() = fetch("Lumen/Home") { parseHome(JSONObject(it)) }

    suspend fun home(): Library {
        val data = homeData()
        if (data.featured.isEmpty()) return data
        val config = try { request("Lumen/ClientConfig") } catch (_: IOException) { return data }
        return if (config.optBoolean("TrailerPreview"))
            data.copy(previewDelay = config.optInt("TrailerDelaySeconds", 4).coerceIn(0, 30),
                onlinePreviews = config.optBoolean("YouTubeTrailers"))
        else data
    }
    suspend fun libraries() = collections(request("UserViews"))

    // Box sets of a library: the desktop client's Collections tab, also scoped by the library's parentId.
    suspend fun browse(collection: Collection?, favorites: Boolean, term: String, start: Int, sort: Sort = Sort.TITLE,
                       filter: Filter = Filter.ALL, narrow: Narrow = Narrow(), boxSets: Boolean = false): Page {
        val path = "$base/Items".toHttpUrl().newBuilder()
            .addQueryParameter("recursive", "true")
            .addQueryParameter("includeItemTypes", if (boxSets) "BoxSet" else collection?.kind ?: "Movie,Series")
            .addQueryParameter("fields", "Overview")
            .addQueryParameter("enableUserData", "true")
            .addQueryParameter("sortBy", sort.field)
            .addQueryParameter("sortOrder", if (sort == Sort.TITLE) "Ascending" else "Descending")
            .addQueryParameter("startIndex", start.toString())
            .addQueryParameter("limit", "36")
        collection?.id?.let { path.addQueryParameter("parentId", it) }
        val filters = listOfNotNull(if (favorites) "IsFavorite" else null, filter.value)
        if (filters.isNotEmpty()) path.addQueryParameter("filters", filters.joinToString(","))
        if (term.isNotBlank()) path.addQueryParameter("searchTerm", term.trim())
        path.narrow(narrow)
        val data = request(path.build().toString().removePrefix("$base/"))
        return browsePage(data)
    }

    suspend fun seasons(id: String) = titles(request("Shows/$id/Seasons"))
    suspend fun episodesOf(id: String, seasonId: String) =
        episodes(request("Shows/$id/Episodes?isMissing=false&seasonId=$seasonId&fields=Overview&enableUserData=true"))
    suspend fun seriesTarget(id: String): Title? = coroutineScope {
        awaitStops()
        suspend fun candidate(path: String) = try {
            titles(request(path)).firstOrNull()
        } catch (_: IOException) { null }
        val resume = async { candidate("UserItems/Resume?parentId=$id&includeItemTypes=Episode&limit=1") }
        val next = async { candidate("Shows/NextUp?seriesId=$id&enableResumable=false&limit=1") }
        val target = resume.await() ?: next.await() ?: firstRegularEpisode(request("Shows/$id/Episodes?isMissing=false&enableUserData=true"))
        target?.also(::reconcile)
    }

    fun stream(id: String) = "$base/Videos/$id/stream?static=true"
    fun art(path: String, width: Int) = "$base/$path?maxWidth=$width&quality=85"
}
