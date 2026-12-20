package io.turnal.lumen.tv

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.tv.material3.Text
import java.io.File
import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

internal data class UpdateState(
    val checking: Boolean = false,
    /** Build number of a downloaded APK that passed every check. */
    val ready: Int? = null,
    /** An automatic check found [ready] and the viewer hasn't answered the offer yet. */
    val offer: Boolean = false,
    val message: String? = null,
)

/**
 * A foreground check, like the WebView app's: no service, no GitHub token and no Jellyfin data. State lives for the
 * process so the automatic check and the on-demand page share one download.
 */
internal object NativeUpdater {
    private const val LAST_CHECK = "checkedAt"
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private class InvalidBuild : IOException()
    private var manual = false

    var state by mutableStateOf(UpdateState())
        private set

    /** Debug and benchmark builds carry the debug signature and could never install a signed release. */
    val enabled get() = BuildConfig.UPDATES

    fun check(context: Context, requested: Boolean) {
        if (!enabled) return
        val app = context.applicationContext
        val settings = app.getSharedPreferences("native-updates", Context.MODE_PRIVATE)
        if (requested) {
            manual = true
            state = state.copy(message = "Checking GitHub for Lumen Native updates…")
        }
        if (state.checking) return
        val now = System.currentTimeMillis()
        if (!requested && !CheckSchedule.due(now, settings.getLong(LAST_CHECK, 0))) return
        // Recheck the feed even after Later. download() reuses the verified file while it is still current.
        state = state.copy(checking = true)
        scope.launch {
            var update: Release? = null
            val outcome = try {
                update = withContext(Dispatchers.IO) { download(app) }
                if (update == null) CheckOutcome.CURRENT else CheckOutcome.UPDATE
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (rejected: InvalidBuild) {
                CheckOutcome.REJECTED
            } catch (unavailable: Exception) {
                CheckOutcome.UNREACHABLE
            }
            settings.edit().putLong(LAST_CHECK, CheckSchedule.recorded(System.currentTimeMillis(), outcome)).apply()
            val requestedNow = manual
            manual = false
            state = UpdateState(ready = update?.code, offer = update != null && !requestedNow,
                message = if (!requestedNow) null else when (outcome) {
                    CheckOutcome.UPDATE -> "Build ${update!!.code} is downloaded and verified."
                    CheckOutcome.CURRENT -> "No newer Lumen Native release is available."
                    else -> "Couldn’t check or verify the update. Try again later."
                })
        }
    }

    fun postpone() { state = state.copy(offer = false) }

    fun clearMessage() { if (!state.checking) state = state.copy(message = null) }

    private fun download(app: Context): Release? {
        val pm = app.packageManager
        val installed = facts(pm.getPackageInfo(app.packageName, FLAGS))!!
        val apk = NativeUpdateProvider.apk(app)
        val update = NativeRelease.latest(installed.versionCode)
        if (update == null) {
            apk.delete()
            return null
        }
        if (apk.isFile) {
            try {
                apk.inputStream().use { update.verify(it) }
                if (acceptsUpdate(installed, archive(pm, apk), update.code)) return update
            } catch (stale: IOException) {
                // A different build may have replaced the one the viewer postponed.
            }
        }
        val part = File(app.filesDir, "update.part.apk")
        try {
            try {
                part.outputStream().use { GitHub.fetch(NativeRelease.download(update.code), it, update.bytes) }
            } catch (rejected: Release.TooLarge) {
                throw InvalidBuild()
            }
            try {
                part.inputStream().use { update.verify(it) }
            } catch (rejected: IOException) {
                throw InvalidBuild()
            }
            if (!acceptsUpdate(installed, archive(pm, part), update.code)) throw InvalidBuild()
            if (!part.renameTo(apk)) throw IOException("Cannot save update")
            return update
        } finally {
            part.delete()
        }
    }

    // The int flag overloads are deprecated on API 33+ but are the only ones down to minSdk 26.
    @Suppress("DEPRECATION")
    private val FLAGS = if (Build.VERSION.SDK_INT >= 28) PackageManager.GET_SIGNING_CERTIFICATES else PackageManager.GET_SIGNATURES

    @Suppress("DEPRECATION") // See FLAGS.
    private fun archive(pm: PackageManager, file: File) = facts(pm.getPackageArchiveInfo(file.absolutePath, FLAGS))

    @Suppress("DEPRECATION") // versionCode and signatures are the only fields before API 28.
    private fun facts(info: PackageInfo?): PackageFacts? {
        info ?: return null
        val signers = if (Build.VERSION.SDK_INT >= 28) info.signingInfo?.apkContentsSigners else info.signatures
        val code = if (Build.VERSION.SDK_INT >= 28) info.longVersionCode else info.versionCode.toLong()
        val debuggable = ((info.applicationInfo?.flags ?: 0) and ApplicationInfo.FLAG_DEBUGGABLE) != 0
        return PackageFacts(info.packageName, code, signers?.map { it.toByteArray() }, debuggable)
    }

    fun install(context: Context, askPermission: Boolean, openSettings: (Intent) -> Unit) {
        if (state.ready == null) return
        if (!NativeUpdateProvider.apk(context).isFile) {
            state = state.copy(ready = null, offer = false)
            toast(context, "The update is no longer downloaded. Check for updates again.")
            return
        }
        try {
            if (context.packageManager.canRequestPackageInstalls()) {
                context.startActivity(Intent(Intent.ACTION_VIEW)
                    .setDataAndType(NativeUpdateProvider.uri(context), NativeUpdateProvider.TYPE)
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
            } else if (askPermission) {
                toast(context, "Allow installs from Lumen Native, then return here.")
                openSettings(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}")))
            } else {
                toast(context, "Installation canceled. You can retry from App updates.")
            }
        } catch (unavailable: ActivityNotFoundException) {
            toast(context, "This TV requires a manual APK installation.")
        } catch (unavailable: SecurityException) {
            toast(context, "This TV requires a manual APK installation.")
        }
    }

    private fun toast(context: Context, text: String) = Toast.makeText(context, text, Toast.LENGTH_LONG).show()
}

/** Returns an install action that asks once for the unknown-sources permission and retries when the viewer returns. */
@Composable
private fun rememberInstall(): () -> Unit {
    val context = LocalContext.current
    val settings = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        NativeUpdater.install(context, askPermission = false) {}
    }
    return remember(context, settings) { { NativeUpdater.install(context, askPermission = true) { settings.launch(it) } } }
}

/**
 * Checks GitHub at most daily whenever the app resumes while this is composed, then offers a verified update. Place
 * it only where a dialog may interrupt, such as Home, never over playback.
 */
@Composable
fun NativeUpdates() {
    val context = LocalContext.current
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    DisposableEffect(lifecycle, context) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) NativeUpdater.check(context, requested = false)
        }
        lifecycle.addObserver(observer)
        onDispose { lifecycle.removeObserver(observer) }
    }
    val state = NativeUpdater.state
    val install = rememberInstall()
    val code = state.ready ?: return
    if (!state.offer) return
    Dialog(onDismissRequest = NativeUpdater::postpone) {
        Column(Modifier.widthIn(max = 490.dp).background(Ink, RoundedCornerShape(16.dp)).padding(26.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)) {
            Text("Update Lumen Native?", color = Color.White, fontSize = 22.sp)
            Text("Build $code is downloaded and verified. Android will ask you to confirm installation.", color = Muted)
            Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                Action("Later", first = true, click = NativeUpdater::postpone)
                Action("Install") {
                    NativeUpdater.postpone()
                    install()
                }
            }
        }
    }
}

/** On-demand update status, check and install. Back and the Back action both call [back]. */
@Composable
fun NativeUpdatePage(back: () -> Unit) {
    val state = NativeUpdater.state
    val context = LocalContext.current
    val install = rememberInstall()
    BackHandler(onBack = back)
    LaunchedEffect(Unit) { NativeUpdater.clearMessage() }
    Welcome {
        Heading("App updates")
        Text("Lumen Native ${BuildConfig.VERSION_NAME} · build ${BuildConfig.VERSION_CODE}", color = Muted)
        val status = when {
            !NativeUpdater.enabled -> "Updates are off in debug and benchmark builds. Uninstall this build and " +
                "install the signed release once to receive updates."
            state.message != null -> state.message
            state.ready != null -> "Build ${state.ready} is downloaded and verified."
            else -> "Lumen Native checks GitHub Releases once a day."
        }
        Text(status, color = Color.White, modifier = Modifier.widthIn(max = 560.dp))
        Row(horizontalArrangement = Arrangement.spacedBy(18.dp)) {
            val ready = state.ready
            if (ready != null) Action("Install build $ready", first = true, click = install)
            if (NativeUpdater.enabled) {
                Action(if (state.checking) "Checking…" else "Check now", first = ready == null) {
                    NativeUpdater.check(context, requested = true)
                }
            }
            Action("Back", first = ready == null && !NativeUpdater.enabled, click = back)
        }
        Text("Downloads come from GitHub and are verified before Android asks you to confirm.",
            color = Muted, fontSize = 13.sp)
    }
}
