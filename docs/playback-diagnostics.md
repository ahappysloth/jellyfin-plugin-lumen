# Playback diagnostics

What Lumen records when a title won't play, what it can and can't control, and a proposed automatic retry.

## Where to look

- **Dashboard → Plugins → Lumen → Playback.** Every problem Lumen's web player and native TV app reported, newest first: the title, user, device, what failed, the stream, how it ended and what to try. **What keeps happening** groups repeats by failure, codec and device. **Copy report** leaves out users and titles.
- **Jellyfin's log.** Search for `Playback problem`. Each problem is one line, with another when its end is known. A slow retry can add one more:

  `Playback problem: Dune (2021), alice, Chrome 143, Windows. The device's decoder failed (PIPELINE_ERROR_DECODE) at 0:00 before the first frame. DirectPlay / mkv / hevc 10-bit HDR10 3840x2160 / eac3 6 ch. Result: no further stream was tried.`

The newest 200 are kept in `lumen/playback-problems.json` in Jellyfin's data folder, across restarts. **Clear** empties the list but not the log.

## What people see

**Web, phone browsers and the WebView TV app.** Lumen watches the player from the moment its loading screen opens.

- When the decoder fails and nothing recovers it, a **Playback problem** window says so, with **Copy details** and **Close**. Close stops the stuck player and returns to the title. In a Watch together group, or when jellyfin-web never set up its player, Close reloads the page instead, so the others in the group aren't stopped.
- When Jellyfin tries another stream and it plays, Lumen shows nothing extra. **Playback info** in the player lists the problem and what followed.
- After 45 seconds with no progress, Lumen says so and offers the details. Lumen reports a stall as a stall. It never calls one a decoder failure.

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
| Result | recovered, retrying, no further stream was tried, or gave up |

The device sends its report to its own Jellyfin server and nowhere else. It sends when playback fails and again as the outcome changes. The server adds the time, and takes the user from the sign-in and the title from the library. Only administrators can read the list. Each user can send 60 reports in 10 minutes. A converted stream that fails before jellyfin-web has set up its player can't be matched to a title, so the person sees it but the server isn't told. On the web, a title the server refuses to prepare isn't reported either: jellyfin-web shows its own message and no player starts.

Privacy rules, enforced in `client/src/playback/diagnostics/report.ts`, `PlaybackDiagnostics.kt` and again on the server in `PlaybackProblems.cs`, with tests:

- Never copy an error's message. Browsers and Media3 can put the stream address in it. The device passes only known error names, and the server only text shaped like one.
- Codec, container, device and decoder names must match a short character pattern, or they are left out.
- No file names, paths, server addresses, session IDs or tokens, on the device or the server.
- What a person can copy has no titles, user names or item IDs either. The settings page and the log do name the user and title, for the administrator. Check log lines before posting them publicly.

## Who controls what

| Client | Runs Lumen's code | Can report | Who retries |
|---|---|---|---|
| Browsers, the installed web app, Lumen's WebView TV app | Yes | Media errors, stalls, method, codecs, result | jellyfin-web |
| Lumen's native TV app | Its own player | Media3 error name, decoder name, method, codecs, result | Lumen |
| Apps that wrap jellyfin-web with a native player | Partly | jellyfin-web's own events only, and no stalls: there is no `<video>` to watch | That app |
| Other Jellyfin apps, and cast targets | No | Nothing | That app |

The server plugin can't see a decoder fail on a device. A page also can't read what Chrome shows in `chrome://media-internals`, such as `D3DVideoDecoderWrapper not created`. A browser that says it can play HEVC may still fail to start the decoder, so that claim is reported but never treated as proof.

## Why the web player can sit at 0:00

jellyfin-web 12.4 already retries a failed direct play with a video transcode. It keeps the position and tracks, and stops after a small number of attempts. But it starts listening for errors on the `<video>` only after `play()` settles, and it treats an aborted `play()` as success. A decoder that fails before the first frame is therefore never reported to it.

Tested on Jellyfin 12.4 with a VP9 stream damaged in the browser, using Chrome on macOS:

- **Damaged from the first frame:** the browser reported a decode error, jellyfin-web asked for no second stream, and the page stayed on the loading screen.
- **Damaged a few seconds in:** jellyfin-web asked for a transcode and playback continued with the same audio track.

This matches direct-played HEVC stalling at 0:00 on Windows, but that failure was not reproduced. Why Windows didn't create the D3D decoder is unknown.

A stall during an audio-only conversion is a different path (HLS). From reading the code, hls.js errors more than three seconds apart may be "recovered" repeatedly without reaching the transcode retry. That has not been reproduced.

## Proposal: hand the missed error to jellyfin-web, once

Not implemented. Lumen would pass the error it saw to jellyfin-web's existing handler instead of building a second retry.

Retry only when all of these are true:

1. The `<video>` reported a decode error (`MediaError` code 3). An unsupported-source error (code 4) can also mean a network or server problem, so leave it out at first.
2. The player is jellyfin-web's local one, not a cast target or a native player.
3. jellyfin-web has not reacted: same play session, and no error event of its own.
4. The server says it can transcode this source, and the current stream isn't already a video transcode.
5. The person isn't in a Watch together group, where a new stream could disturb the others.
6. Lumen hasn't already done this for the item since the person pressed Play.

**Never retry on a stall.** A slow disk, network or transcode looks the same, and another transcode adds load. Offer details instead.

**Position and tracks.** jellyfin-web reuses its position and its audio and subtitle choices. In a trial against Jellyfin 12.4, triggering its handler after an early failure at 0:08 produced exactly one new request, at 0:08 with the same audio track and video copying off, and it played. Subtitles were off in that trial. Image and styled subtitles may be burned in on a retry.

**Loops.** Lumen acts once, then jellyfin-web's own limit applies. If that fails too, the Playback problem window shows.

**Risks to check first:**

- The server picks the output codec. With HEVC encoding on, a retry could return HEVC to a device that just failed to decode it.
- A retry uses the server's encoder. If the account can't transcode, there is no retry.
- It relies on jellyfin-web's internal event, so each Jellyfin upgrade needs the end-to-end test.
- Test on the affected Windows PC, Safari, and a real TV before turning it on by default.

**Native TV already retries.** When direct play fails, it asks for H.264/AAC. When only the audio track has no decoder and the video is H.264, it first asks for converted audio. It keeps position, tracks and pause state. A failed H.264/AAC stream ends in "Playback unavailable". Direct play is converted after any player error, including network errors, which is broader than the rule above. A follow-up could ask for the same stream again after a network error.

## Tests

- `client/src/playback/diagnostics/*.test.ts(x)`: classification, privacy and results.
- `tests/Jellyfin.Plugin.Lumen.Tests/Api/PlaybackProblemsControllerTests.cs`: storing, the log line, limits and privacy on the server.
- `client/src/admin/playback/PlaybackTab.test.tsx`: the settings page's tab.
- `e2e/specs/playback-diagnostics.spec.ts`: damages a stream in the browser only, then checks the early and late failures, and the Playback tab, against a real server.
- `native-tv/src/test/java/io/turnal/lumen/tv/PlaybackDiagnosticsTest.kt`: classification, next step and privacy.
