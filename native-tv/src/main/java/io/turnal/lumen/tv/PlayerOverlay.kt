package io.turnal.lumen.tv

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shadow
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import java.util.Locale

internal enum class PlayerAction(val label: String, val icon: Int) {
    BACK("Back", R.drawable.ic_arrow_left), OPTIONS("Options", R.drawable.ic_settings),
    NEXT("Next episode", R.drawable.ic_skip_next), MUTE("Mute", R.drawable.ic_volume),
    UNMUTE("Unmute", R.drawable.ic_mute)
}

private val OverlayText = TextStyle(fontFamily = Inter, color = Color.White, fontWeight = FontWeight.Medium,
    shadow = Shadow(Color.Black.copy(.75f), Offset(0f, 2f), 5f))

@Composable
private fun Symbol(icon: Int, size: Int, color: Color = Color.White) {
    Image(painterResource(icon), contentDescription = null, modifier = Modifier.size(size.dp),
        colorFilter = androidx.compose.ui.graphics.ColorFilter.tint(color))
}

@Composable
internal fun PlayerHeader(heading: PlayerHeading, actions: List<PlayerAction>, focused: Int?, click: (Int) -> Unit) {
    Row(Modifier.fillMaxWidth().padding(start = 42.dp, end = 58.dp, top = 34.dp),
        horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        Row {
            actions.forEachIndexed { i, action ->
                val selected = focused == i
                Box(Modifier.width(66.dp).height(48.dp).semantics {
                    contentDescription = action.label
                    this.selected = selected
                }.clickable(role = Role.Button) { click(i) }, contentAlignment = Alignment.Center) {
                    Symbol(action.icon, if (selected) 34 else 28, Color.White.copy(if (selected) 1f else .86f))
                    if (selected) Text(action.label.uppercase(Locale.US), style = OverlayText,
                        fontWeight = FontWeight.SemiBold, fontSize = 13.sp, textAlign = TextAlign.Center,
                        maxLines = 1, modifier = Modifier.offset(y = 38.dp).requiredWidth(130.dp))
                }
            }
        }
        Column(Modifier.weight(1f).padding(top = 5.dp), horizontalAlignment = Alignment.End,
            verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(heading.title, style = OverlayText, fontWeight = FontWeight.SemiBold, fontSize = 16.sp,
                overflow = TextOverflow.Ellipsis, maxLines = 1)
            if (heading.episode.isNotBlank()) Text(heading.episode, style = OverlayText, fontSize = 15.sp,
                color = Color.White.copy(.88f), overflow = TextOverflow.Ellipsis, maxLines = 1)
        }
    }
}

@Composable
private fun Timeline(shown: Long, duration: Long, preview: Boolean, tiles: Tiles?, modifier: Modifier) {
    val clockWidth = if (duration >= 3_600_000) 75.dp else 50.dp
    Row(modifier, verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
        Text(clock(shown), style = OverlayText, fontSize = 16.sp, maxLines = 1,
            textAlign = TextAlign.End, modifier = Modifier.width(clockWidth))
        BoxWithConstraints(Modifier.weight(1f).height(14.dp), contentAlignment = Alignment.CenterStart) {
            val fraction = (shown.toFloat() / duration.coerceAtLeast(1L)).coerceIn(0f, 1f)
            Canvas(Modifier.fillMaxSize().semantics {
                contentDescription = "Timeline"
                progressBarRangeInfo = ProgressBarRangeInfo(fraction, 0f..1f)
            }) {
                val thickness = (if (preview) 5.dp else 3.dp).toPx()
                val end = Offset(size.width * fraction, center.y)
                drawLine(Color.White.copy(.55f), Offset(0f, center.y), Offset(size.width, center.y), thickness, StrokeCap.Round)
                if (fraction > 0) drawLine(Accent, Offset(0f, center.y), end, thickness, StrokeCap.Round)
                if (preview) drawCircle(Color.White, 6.dp.toPx(), end)
            }
            if (preview) {
                val width = minOf(maxWidth, if (tiles != null) 216.dp else 110.dp)
                val x = (maxWidth * fraction - width / 2).coerceIn(0.dp, maxWidth - width)
                Column(Modifier.offset(x, (-22).dp).width(width).wrapContentHeight(Alignment.Bottom, unbounded = true)
                    .background(Ink, RoundedCornerShape(10.dp)).padding(5.dp),
                    horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    if (tiles != null) SeekThumbnail(tiles, shown)
                    Text(clock(shown), style = OverlayText, fontSize = 15.sp)
                }
            }
        }
        Text(clock((duration - shown).coerceAtLeast(0)), style = OverlayText, fontSize = 16.sp,
            maxLines = 1, modifier = Modifier.width(clockWidth))
    }
}

@Composable
internal fun PlayerBar(paused: Boolean, position: Long, duration: Long, target: Long?, tiles: Tiles?,
                       chips: List<LanguageChip>, focused: PlayerRow, chipIndex: Int,
                       toggle: () -> Unit, choose: (Int) -> Unit) {
    val highlighted = focused == PlayerRow.TRANSPORT && target == null
    BoxWithConstraints(Modifier.fillMaxWidth(.81f).padding(bottom = 34.dp)) {
        val chipWidth = minOf(248.dp, ((maxWidth - 67.dp - 98.dp - 20.dp) / 2).coerceAtLeast(0.dp))
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(9.dp)) {
            Box(Modifier.size(58.dp).clip(CircleShape).background(if (highlighted) Color.White else Color.Black.copy(.56f))
                .semantics { contentDescription = if (paused) "Play" else "Pause"; selected = highlighted }
                .clickable(role = Role.Button, onClick = toggle), contentAlignment = Alignment.Center) {
                Symbol(if (paused) R.drawable.ic_play else R.drawable.ic_pause, 29, if (highlighted) Ink else Color.White)
            }
            Timeline(target ?: position, duration, target != null, tiles, Modifier.weight(1f))
        }
        Row(Modifier.padding(start = 67.dp, top = 46.dp).fillMaxWidth().height(31.dp),
            horizontalArrangement = Arrangement.spacedBy(10.dp, Alignment.CenterHorizontally),
            verticalAlignment = Alignment.CenterVertically) {
            if (target != null) {
                Text("OK to seek  •  Back to cancel", style = OverlayText, fontSize = 13.sp)
            } else chips.forEachIndexed { i, chip ->
                val selected = focused == PlayerRow.LANGUAGES && chipIndex == i
                val tint = if (selected) Ink else Color.White
                Row(Modifier.widthIn(max = if (chip.choice == null) 98.dp else chipWidth)
                    .clip(CircleShape).background(if (selected) Color.White else Color(0xb33f4046))
                    .semantics { this.selected = selected; if (chip.active) stateDescription = "Current" }
                    .clickable(role = Role.Button) { choose(i) }.padding(horizontal = 14.dp, vertical = 5.dp),
                    verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    if (chip.active) Symbol(R.drawable.ic_check, 15, tint)
                    Text(chip.label, fontFamily = Inter, color = tint, fontWeight = FontWeight.SemiBold,
                        fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
            }
        }
    }
}
