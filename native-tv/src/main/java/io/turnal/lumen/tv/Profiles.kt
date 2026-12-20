package io.turnal.lumen.tv

import android.content.SharedPreferences
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.tv.material3.Text
import java.util.UUID

internal data class Profile(val device: String, val address: String, val name: String, val user: String)

internal class Profiles(private val store: SharedPreferences) {
    private fun read(id: String) = Profile(id, store.getString("$id.address", "").orEmpty(),
        store.getString("$id.name", null) ?: "Jellyfin", store.getString("$id.user", "").orEmpty())

    init {
        // Preserve the original Quick Connect session and its device identity on first upgrade.
        val legacy = store.getString("token", null)
        val address = store.getString("address", null)
        if (legacy != null && address != null) {
            val id = store.getString("device", null) ?: UUID.randomUUID().toString()
            store.edit().putStringSet("profiles", setOf(id)).putString("active", id)
                .putString("$id.token", legacy).putString("$id.address", address)
                .remove("token").remove("device").apply()
        }
    }
    val saved get() = store.getStringSet("profiles", emptySet()).orEmpty().sorted().map(::read)
    val active get() = saved.find { it.device == store.getString("active", null) }
    val address get() = store.getString("address", "").orEmpty()
    fun token(profile: Profile) = store.getString("${profile.device}.token", null)
    fun select(profile: Profile) {
        store.edit().putString("active", profile.device).putString("address", profile.address).apply()
    }
    fun save(profile: Profile, token: String, replacing: Profile? = null) {
        val id = profile.device
        val old = replacing?.device?.takeUnless { it == id }
        val ids = saved.map { it.device }.filterNot { it == old }.toSet() + id
        val editor = store.edit()
        if (old != null) editor.remove("$old.name").remove("$old.address").remove("$old.user").remove("$old.token")
        editor.putStringSet("profiles", ids)
            .putString("$id.name", profile.name).putString("$id.address", profile.address)
            .putString("$id.user", profile.user).putString("$id.token", token)
            .putString("active", id).putString("address", profile.address).apply()
    }
    fun remove(profile: Profile) {
        val id = profile.device
        store.edit().putStringSet("profiles", saved.map { it.device }.toSet() - id)
            .remove("$id.name").remove("$id.address").remove("$id.user").remove("$id.token")
            .remove("active").apply()
    }
}

internal data class ProfileMenu(val current: Profile, val profiles: List<Profile>, val select: (Profile?) -> Unit)
internal val LocalProfiles = staticCompositionLocalOf<ProfileMenu?> { null }

@Composable
internal fun ProfilePicker(profiles: List<Profile>, current: Profile?, back: () -> Unit, select: (Profile?) -> Unit) {
    BackHandler(enabled = current != null, onBack = back)
    Welcome {
        Heading("Who’s watching?")
        Text("Anyone using this TV can open a saved profile.", color = Muted)
        Column(Modifier.heightIn(max = 235.dp).verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(12.dp)) {
            profiles.forEachIndexed { i, profile ->
                Action(profile.name + "   ·   " + profile.address + if (current == profile) "   ✓" else "",
                    first = if (current == null) i == 0 else profile == current, icon = R.drawable.ic_user) {
                    if (profile == current) back() else select(profile)
                }
            }
            Action("Add profile", first = profiles.isEmpty(), icon = R.drawable.ic_plus) { select(null) }
        }
    }
}
