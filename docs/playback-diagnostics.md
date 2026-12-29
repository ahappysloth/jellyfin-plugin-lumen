# Playback diagnostics

What Lumen records when a title won't play, what it can and can't control, and how it gets a converted video when a device's decoder fails.

## Where to look

- **Dashboard → Plugins → Lumen → Playback.** Every problem Lumen's web player and native TV app reported, newest first: the title, user, device, what failed, the stream, how it ended and what to try. **What keeps happening** groups repeats by failure, codec and device. **Copy report** leaves out users and titles. **Technical details** has the session and **What happened**: the steps on the device and the streams the server was told about, by the server's clock.
- **Jellyfin's log.** Search for `Playback problem`. Each problem is one line, with another when its end is known. A slow retry can add one more:

  `Playback problem: Dune (2021), alice, Chrome 143, Windows. The device's decoder failed (PIPELINE_ERROR_DECODE) at 0:00 before the first frame. DirectPlay / mkv / hevc 10-bit HDR10 3840x2160 / eac3 6 ch. Result: no further stream started.`

  With an error window of Jellyfin's, the line also says which (`Jellyfin showed PlaybackError.PLAYER_ERROR`). `Session` is the start of a converted stream's play session ID, and `Before it` has the last few steps.

The newest 200 are kept in `lumen/playback-problems.json` in Jellyfin's data folder, across restarts. **Clear** empties the list but not the log.

## What people see

**Web, phone browsers and the WebView TV app.** Lumen watches the player from the moment its loading screen opens.

- When the decoder fails before the first frame, Lumen has Jellyfin retry with a converted video, once. The loading screen stays up until it plays, a few seconds longer than usual.
- When the decoder fails and nothing recovers it, a **Playback problem** window says so, with **Copy details** and **Close**. Close stops the stuck player and returns to the title. In a Watch together group, or when jellyfin-web never set up its player, Close reloads the page instead, so the others in the group aren't stopped.
- When Jellyfin tries another stream and it plays, Lumen shows nothing extra. **Playback info** in the player lists the problem and what followed.
- After 45 seconds with no progress, Lumen says so and offers the details. Lumen reports a stall as a stall. It never calls one a decoder failure.

- Jellyfin's own **Playback Error** window is left as it is, and reported with the error it showed. Lumen adds no window of its own when that's all there was.

**Native TV app.** The "Playback unavailable" screen lists the last streams that were tried and why each failed. The player's info panel shows the last problem when a later stream worked.

## What a report holds

The details window also shows the local time, Lumen's build, the browser with its major version, and the system.

| Field | Example |
|---|---|
| Problem | decoder, unsupported format, network, stall, or a player error |
| Error name | `PIPELINE_ERROR_DECODE`, `DECODER_INIT_FAILED` |
| Position | 0:08, before the first frame |
| Method | direct play, direct stream or transcode |
| Codecs | the file's, and those the server sent when it converts |
| Tracks | the audio track in use, and the subtitle format or off |
| Browser's claim | whether the browser says it can play this video |
| Result | recovered, retrying, no further stream started, or gave up |
| Session | the first 8 characters of a stream's play session ID, when it has one (direct play has none) |
| Jellyfin showed | the key of the error window: `PlaybackError.PLAYER_ERROR`, `ErrorDefault`, or `unknown` for one Lumen doesn't know |
| Steps | the last 12, and the 12 up to the failure when more came after it: Play, the next-episode card, Next, Back, a page change, "Are you still watching?", and the player starting and stopping, each in seconds from the failure |

The device sends its report to its own Jellyfin server and nowhere else. It sends when playback fails, again as the outcome changes, and once more 5 seconds after playback has failed for good. The server works out the time, and takes the user from the sign-in and the title from the library. Only administrators can read the list. Each user can send 60 reports in 10 minutes. A converted stream that fails before jellyfin-web has set up its player can't be matched to a title, so the person sees it but the server isn't told. On the web, a title the server refuses to prepare is reported through the error window jellyfin-web shows. If that comes before Lumen's diagnostics have loaded, on the first Play since the page opened, nothing is reported.

### Matching a report to the logs

Jellyfin's log goes by the server's time and rarely names a stream: "FFmpeg exited with code 0" could be anyone's. So a report is put on the server's clock:

- The device sends how long ago the failure was, and each step's distance from it. It never sends a time, so a wrong clock on the device doesn't matter. The delay of the network is the only error, usually well under a second.
- The server keeps the last 20 starts and stops each device told it about, in memory (`PlaybackEvents.cs`), and lists those since the first step with the steps (without steps, those from a minute before the failure). The start of the playback that failed is among them however long ago it was. A start's time is close to the one in the FFmpeg log's file name when the video was converted.
- A failure soon after a server restart has no starts from before it.

### The error window

jellyfin-web's playback manager shows its window for more than it reports: a refused or failed start, a stream with no address and a missing player come with no event. It words every one of them with `globalize.translate`, the error's key and then the window's title, so Lumen listens there (`client/src/compat/errorWindow.ts`). A window that comes with a failure already reported is added to that report. When jellyfin-web shows two in a row, the first is kept. When the server refuses another quality or track for a stream that plays, the report says playback went on. A song's failure isn't reported, unless Jellyfin can't say what it was, as for a deleted one.

One way to get such an error after Back, seen in a test: go back while a title, or the next episode, is still starting. jellyfin-web goes on starting it, and if the server then fails the request, the window opens over whichever page is there.

Privacy rules, enforced in `client/src/playback/diagnostics/report.ts`, `PlaybackDiagnostics.kt` and again on the server in `PlaybackProblems.cs`, with tests:

- Never copy an error's message. Browsers and Media3 can put the stream address in it. The device passes only known error names, and the server only text shaped like one.
- Codec, container, device and decoder names must match a short character pattern, or they are left out.
- No file names, paths, server addresses or tokens, on the device or the server. Of a play session ID, only the first 8 characters: enough to find it by, not enough to ask the server for its stream.
- An error window is known by its key, from a list. Its text isn't read. Steps are names from a list too.
- What a person can copy has no titles, user names or item IDs either. The settings page and the log do name the user and title, for the administrator. Check log lines before posting them publicly.

## Who controls what

| Client | Runs Lumen's code | Can report | Who retries |
|---|---|---|---|
| Browsers, the installed web app, Lumen's WebView TV app | Yes | Media errors, stalls, method, codecs, result | jellyfin-web, told by Lumen of an error it missed |
| Lumen's native TV app | Its own player | Media3 error name, decoder name, method, codecs, result | Lumen |
| Apps that wrap jellyfin-web with a native player | Partly | jellyfin-web's own events only, and no stalls: there is no `<video>` to watch | That app |
| Other Jellyfin apps, and cast targets | No | Nothing | That app |

The server plugin can't see a decoder fail on a device. A page also can't read what Chrome shows in `chrome://media-internals`, such as `D3DVideoDecoderWrapper not created`. A browser that says it can play HEVC may still fail to start the decoder, so that claim is reported but never treated as proof.

## Why jellyfin-web can sit at 0:00

jellyfin-web 12.4 already retries a failed direct play with a video transcode. It keeps the position and tracks, and stops after a small number of attempts. But it starts listening for errors on the `<video>` only after `play()` settles, and it treats an aborted `play()` as success. A decoder that fails before the first frame is therefore never reported to it.

Tested on Jellyfin 12.4 with a VP9 stream damaged in the browser, using Chrome on macOS:

- **Damaged from the first frame:** the browser reported a decode error and jellyfin-web asked for no second stream. Without Lumen's retry the page stays on the loading screen.
- **Damaged a few seconds in:** jellyfin-web asked for a transcode and playback continued with the same audio track.

The same happens when only the sound is converted: the video is copied into the new stream, so it reaches the same decoder.

A Windows PC's report shows this with direct-played HEVC: `PIPELINE_ERROR_DECODE` before the first frame, from a browser that says it plays HEVC, and no further stream. Why Windows didn't create the decoder is a question for that PC (its graphics driver and browser), not for Lumen.

## The retry: the missed error is handed to jellyfin-web, once

Lumen passes the error it saw to jellyfin-web's own handler (`handOver` in `client/src/playback/diagnostics/watch.ts`) instead of building a second retry. It does so only when all of these are true:

1. The `<video>` reported a decode error (`MediaError` code 3). An unsupported-source error (code 4) can also mean a network or server problem, so it's left out.
2. The player is jellyfin-web's local one, not a cast target or a native player.
3. jellyfin-web has not reacted a second later: same stream, no error event of its own, and no request for another stream.
4. The server says it can convert this title for this user, and the video isn't converted already. A stream with only its sound converted counts as not converted: Lumen asks the server which it is, as long as the answer is about this title.
5. The person isn't in a Watch together group, where a new stream could disturb the others.
6. Lumen hasn't already done this for the title since the person pressed Play.

**Never on a stall.** A slow disk, network or conversion looks the same, and another conversion adds load. Lumen offers the details instead.

**Position and tracks.** jellyfin-web reuses its position and its audio and subtitle choices. Image and styled subtitles may be burned in.

**Moving on cancels it.** By itself, jellyfin-web plays whatever the server answers, even after Stop or when another title has started. Lumen watches these requests (`client/src/compat/streamRetries.ts`) and drops an answer that comes after playback was stopped, another stream came or Play was clicked again. That goes for jellyfin-web's own retries too. Going back while a failed title is being retried stops it, also once the converted stream is loading: jellyfin-web ignores its player stopping then (`isChangingStream`), so Lumen lets it load, for up to a minute, then clears that and stops it. One gap is jellyfin-web's own: when only the sound was converted, it waits for the server to end that conversion before it loads the new stream. Another title played in that moment can be replaced by the old one.

**Loops.** Lumen acts once, then jellyfin-web's own limit applies: at most one more request. If that fails too, or no new stream comes within 15 seconds, Lumen says so. A new stream that comes and never plays is a stall, after 45 seconds.

**Limits:**

- The server picks the output codec. With HEVC encoding on in Dashboard → Playback → Transcoding, the converted video could be HEVC too, and fail the same way.
- It uses the server's encoder, each time such a title is played on that device. If the account can't convert video, there is no retry.
- Firefox may leave `play()` unanswered after the error. jellyfin-web then never sets up its player, and there is nothing to hand the error to: the Playback problem window shows.
- It relies on jellyfin-web's internal event, so each Jellyfin upgrade needs the end-to-end test. Without that event Lumen only reports, as before.

**Native TV already retries.** When direct play fails, it asks for H.264/AAC. When only the audio track has no decoder and the video is H.264, it first asks for converted audio. It keeps position, tracks and pause state. A failed H.264/AAC stream ends in "Playback unavailable". Direct play is converted after any player error, including network errors, which is broader than the rule above. A follow-up could ask for the same stream again after a network error.

## Tests

- `client/src/playback/diagnostics/*.test.ts(x)`: classification, privacy and results.
- `tests/Jellyfin.Plugin.Lumen.Tests/Api/PlaybackProblemsControllerTests.cs`: storing, the log line, limits and privacy on the server.
- `client/src/compat/errorWindow.test.ts`: telling jellyfin-web's error windows apart.
- `client/src/admin/playback/PlaybackTab.test.tsx`: the settings page's tab.
- `e2e/specs/playback-diagnostics.spec.ts`: damages a stream in the browser only, then checks the retry (position, tracks, once only), the failures it can't fix, Jellyfin's error windows with the steps and the server's times, and the Playback tab, against a real server.
- `native-tv/src/test/java/io/turnal/lumen/tv/PlaybackDiagnosticsTest.kt`: classification, next step and privacy.
