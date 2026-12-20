# Lumen Native for Android TV

This experimental Kotlin app uses Compose for TV, Media3 and the Lumen plugin's Home feed. Its application ID is `io.turnal.lumen.tv.nativeapp`. You can install it alongside [Lumen TV](../tv/README.md). They keep separate sign-ins. Signed builds offer [verified updates from GitHub Releases](UPDATES.md). Local debug and benchmark builds keep automatic updates off.

## Try it on a virtual TV

Open `native-tv` as a project in Android Studio with JDK 17 and Android SDK 36. Create an Android TV 1080p device in Device Manager and pick Android TV 12 (API 31). Use ARM64 on Apple silicon. Select the virtual TV and run the app. The local device used for development is named `Lumen_TV_12`.

On the setup screen, move right from **Quick Connect** to **Explore demo** and press OK. This opens generated artwork and sample rows without a server. All demo titles and previews share a 24-second mountain animation with a soft audio tone. Use the virtual remote or arrow keys and Enter.

- Play, More info and Next feature share one row. Next feature returns focus to Play.
- Down moves from the featured title to Continue Watching. Up returns to the feature.
- Left and Right move across posters. OK opens details. Back restores the same poster.
- Back from Home focuses the menu. Highlighting a shortcut leaves the page in place until OK. Down resumes browsing.
- Movies, TV Shows, Favorites and Search open poster grids. Account → Exit demo returns to setup. Top 10 is in the Home rows.
- With Jellyfin connected, the header uses the account’s movie and TV libraries in server order. Search groups movies, shows, episodes and people, then lists additional requestable titles for users with catalog access. For shows, Play tries the in-progress episode, Next Up, then the first regular episode.

## Browse and play

- In Movies, Shows or Favorites, press Up from the first row to reach Sort and Filter. Press OK to cycle through title, recently added and release year, or through all titles, unwatched and watched. Movie libraries also offer In progress. Move right for Genre, Year (individual years or decades) and Rating when the library supplies them. OK opens the options and Back closes them. Use Show to switch between titles and collections.
- Hold OK on a poster and release to open quick actions. Play, More info, Favorite and Mark Watched depend on the title. Select an actor on a Jellyfin title to see their biography and other titles in your library. Person and collection pages list up to 200 titles.
- Open **Account → Watch History** to see recently played titles by day. Consecutive episodes of a show appear together. Posters show active request status, percentage and time remaining when available.
- Playable titles open on Play or Resume. Press Up to reach Back. Move right to Start Over on an in-progress title, play a trailer full screen, change favorites or mark a title watched. Series resume and restart the current episode. Leaving the header stops its preview.
- Search also includes missing titles when the signed-in user has catalog access. Open a title and choose Request. For TV, select the missing seasons. Confirm with Send request. Available or requested seasons cannot be requested again.
- Open **Account → My Requests** for your own requests. Use Left and Right to highlight a status, OK to filter, then Down and OK to open a title. Back restores the list. Up from the filters reaches Refresh. The visible list automatically checks every 10 seconds during downloads and every 45 seconds for pending or queued titles. It stops when nothing is in progress.
- Keep pressing Down to read the full description, browse cast members and open similar titles. Rows depend on the available metadata. Back from a recommendation restores the previous selection.
- On a series, move down past Play, select a season with OK, then move down to its episodes. Press OK on an episode to play it.
- Home and details previews start with sound on and share the mute setting with full-screen trailers for the session. Home uses the configured delay and details wait one second. The app prefers a local trailer and also supports direct IMDb clips. It skips YouTube embeds. Move right to the speaker and tap OK to mute or unmute. Full-screen trailers have the same toggle in the top row. Use the TV remote’s volume keys to change the listening level.
- During playback, press OK to pause or resume. The timeline beside Play shows elapsed and remaining time. With controls visible, Left and Right preview a position in 10-second steps. Hold to move faster, press OK to seek or Back to cancel. Thumbnail previews require Jellyfin Trickplay images. Dedicated rewind and fast-forward keys seek immediately.
- Press Up from Play for Back, Options and Next episode when available. The Options cog opens quality, speed, aspect ratio, timing for text subtitles, episode autoplay and playback information. It also shows your estimated finish time. Back returns to the previous menu or the page you came from.
- Press Down from Play to reach the language shortcuts. The checkmark shows your current selection. Use Other… for all audio and subtitle tracks. Choose profile defaults under **Account → Audio and subtitles**. Select a language, use Jellyfin’s subtitle default or choose Off. Turning off **Remember audio choices** gives your audio language priority over saved tracks. Jellyfin default and servers without the track settings API allow the TV to remember per-show subtitle choices. Automatic selection uses text subtitles. Choose image subtitles manually if the server supports burn-in. If a track fails, Retry starts with automatic quality and no subtitle override.
- Jellyfin intro, recap and credit markers enable skip prompts. At the end of an episode, choose Play now or Watch credits. With autoplay enabled, a final credits marker starts a ten-second countdown. Without markers the next episode starts at the end of the video. Back dismisses the prompt.
- With autoplay on, the app asks Jellyfin for the next episode’s stream URL shortly before the prompt. Highlighting Next episode also prepares it. Playback and progress reporting wait until the switch. The quality selection carries over to the next episode and resets when you leave the player.
- **Options → Quality** offers Automatic and the desktop bitrate limits up to the source’s resolution class. Choose 4K (120 Mbps), 1080p (20 Mbps), 720p (6 Mbps), 480p (3 Mbps) or 360p (1 Mbps). A file under the limit can play at its original resolution. Automatic quality tries direct play when available and falls back to HLS. **Compatibility** requests H.264/AAC over HLS at up to 8 Mbps. The server must allow transcoding for compatibility mode and burned-in subtitles.
- Lumen sends progress to Jellyfin every 10 seconds during playback and on pause, resume, seek, exit and completion. Jellyfin’s watch thresholds determine which items stay in Continue Watching.

## Shared TVs

**Account → Switch profile** lets you add another Jellyfin sign-in with Quick Connect or switch to an existing one. Anyone with the remote can select any saved profile. Disconnect removes only the current sign-in from this app. The last active profile opens automatically.

**Account → TV Home** is off by default. Turning it on makes this profile’s resumable titles, progress and artwork available to the TV launcher. Opening a card in Play Next resumes the title using the active profile. Turning sharing off, switching profiles or disconnecting removes Lumen’s cards. The launcher controls visibility. [Google TV may require certification](https://developer.android.com/training/tv/discovery/watch-next-add-programs) before showing cards in Continue Watching.

## Build and test

With JDK 17 on the path and `ANDROID_HOME` set to the SDK directory, run from this folder.

```sh
./gradlew testDebugUnitTest assembleDebug lintDebug assembleBenchmark
```

Use `build/outputs/apk/debug/lumen-native-tv-debug.apk` for development and `build/outputs/apk/benchmark/lumen-native-tv-benchmark.apk` for timing on hardware. The benchmark build uses R8 and resource shrinking. Both use the local debug key and share app data when installed over each other. Keep them local.

To measure scrolling, capture `adb -s <serial> shell dumpsys gfxinfo io.turnal.lumen.tv.nativeapp framestats` before and after a repeatable route through Home and Top 10. Subtract the starting counters and histogram bins from the final ones. Record cold and warm runs separately. Use `adb -s <serial> logcat -s LumenTV:I` for player startup to first frame. Report whether the source was offline, direct or HLS.

Run tests locally. The unit tests use in-memory responses and a temporary HTTP server on loopback. The project shares the Java server address and discovery logic from `../tv/src`.

## Keep the native styling aligned with Lumen

The native app uses the original TV app’s launcher icon and banner. Inside the app it uses the web client’s Inter fonts, transparent ribbon and Lucide icons. Run `python3 native-tv/sync-art.py` from the repository root after changing those assets. This refresh needs Python with fontTools and Brotli. The generated assets are included in the project so normal builds need only the Android toolchain.

## Test playback with Docker

Android Emulator runs the TV on the host. Docker runs a disposable Jellyfin server. If the local container already exists, use `docker start lumen-native-dev-local` and skip creation and seeding.

For a fresh server, put the Lumen plugin release ZIP at `artifacts/lumen_0.6.9.0.zip`. From the repository root, run the following with Docker, FFmpeg, unzip and Bun installed. Use a fresh fixture directory. The media generator replaces its output.

```sh
mkdir -p artifacts/jellyfin/config/plugins/Lumen_0.6.9.0
unzip -q artifacts/lumen_0.6.9.0.zip -d artifacts/jellyfin/config/plugins/Lumen_0.6.9.0
./scripts/gen-test-media.sh "$PWD/artifacts/jellyfin/media"
docker run -d --name lumen-native-dev-local -p 127.0.0.1:18096:8096 \
  -v "$PWD/artifacts/jellyfin/config:/config" -v "$PWD/artifacts/jellyfin/media:/media:ro" \
  jellyfin/jellyfin:12.4
```

Seed only this isolated container. The fixture setup creates test users, resets the plugin configuration and writes the local E2E session file.

```sh
LUMEN_E2E_BASE_URL=http://127.0.0.1:18096 bun -e 'import setup from "./e2e/support/global-setup.ts"; await setup()'
```

1. On the host, open http://127.0.0.1:18096 and sign in with a fixture account from [the test helper](../e2e/support/api.ts).
2. In Lumen Native, enter `http://10.0.2.2:18096` and press Down, then OK for Quick Connect. Approve the displayed code from that fixture account. The server is bound to loopback, so use manual entry here.
3. Start a 20-second test movie, switch Quality to Compatibility and confirm HLS in the log. Press Back before it ends. Test server-side resume on a longer episode that meets the server’s resume thresholds.
4. To clear the saved sign-in, use Back on Home, open Account and choose Disconnect. Stop the fixture server with `docker stop lumen-native-dev-local`.
