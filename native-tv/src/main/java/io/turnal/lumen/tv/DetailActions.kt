package io.turnal.lumen.tv

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

internal enum class DetailAction(val label: String, val icon: Int) {
    PLAY("Play", R.drawable.ic_play), RESTART("Start Over", R.drawable.ic_replay),
    TRAILER("Play Trailer", R.drawable.ic_film), FAVORITE("Favorite", R.drawable.ic_heart),
    WATCHED("Mark Watched", R.drawable.ic_eye), REQUEST("Request", R.drawable.ic_plus),
    SOUND("Sound", R.drawable.ic_volume)
}

internal fun detailActions(playable: Boolean, resume: Boolean, trailer: Boolean, preview: Boolean,
                           canEdit: Boolean, request: RequestOffer?) = buildList {
    if (playable) {
        add(DetailAction.PLAY)
        if (resume) add(DetailAction.RESTART)
    }
    if (request?.canRequest == true) add(DetailAction.REQUEST)
    if (trailer) add(DetailAction.TRAILER)
    if (canEdit) {
        add(DetailAction.FAVORITE)
        add(DetailAction.WATCHED)
    }
    if (preview) add(DetailAction.SOUND)
}

internal fun DetailAction.caption(title: Title, resume: Boolean, offer: RequestOffer?): String = when (this) {
    DetailAction.PLAY -> if (resume) "Resume" else label
    DetailAction.FAVORITE -> if (title.favorite) "Unfavorite" else label
    DetailAction.WATCHED -> if (title.played) "Mark Unwatched" else label
    DetailAction.REQUEST -> if (offer?.state == "None") label else "Request More"
    else -> label
}

@Composable
internal fun EditDialog(action: DetailAction, page: DetailPage, client: Jellyfin, dismiss: () -> Unit) {
    val info = page.info ?: return
    val title = info.title
    val favorite = action == DetailAction.FAVORITE
    val enabled = if (favorite) !title.favorite else !title.played
    var sending by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    fun close() { if (!sending) dismiss() }
    fun send() {
        if (sending) return
        sending = true
        scope.launch {
            try {
                val id = requireNotNull(title.id)
                client.setFlag(id, favorite, enabled)
                if (!favorite) client.savePosition(id, 0)
                page.info = info.copy(title = if (favorite) title.copy(favorite = enabled)
                    else title.copy(played = enabled, positionMs = 0))
                dismiss()
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (_: Exception) {
                sending = false
                error = true
            }
        }
    }
    Dialog(onDismissRequest = ::close) {
        Column(Modifier.background(Ink, RoundedCornerShape(16.dp)).padding(24.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text("${action.caption(title, false, null)} · ${title.name}", color = Color.White, fontSize = 20.sp)
            if (!favorite && title.kind == "Series") Text("This affects every episode in the series.", color = Muted)
            if (error) Text("Jellyfin couldn't save this change.", color = Color(0xffff9298))
            Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                Action("Cancel", first = true, click = ::close)
                if (sending) Text("Saving…", color = Muted) else Action("Confirm", click = ::send)
            }
        }
    }
}
