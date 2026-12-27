# Lumen for Jellyfin

Lumen gives Jellyfin's web interface a cinematic redesign:
- **Home:** a swipeable rotating hero with optional muted trailer previews (a title's local trailer, or its trailer from IMDb or YouTube if you turn that on), under a floating pill nav to your libraries, favorites, search and settings; personalized rows of landscape cards (Because You Watched, daily genre picks, New For You, curated collections, playlists or tags, plus Popular Genres tiles); "Recently added", "New episode" and "New season" badges.
- **Details:** movie and series pages built around one-click play and resume, with the trailer playing behind them (Seerr's title pages too, with online trailers on); collection pages (the collection's titles, oldest first) and people pages (photo, biography and their titles in your library).
- **Browsing:** Movies, Shows and Collections pages with an endless poster grid, watched/genre filters and sorting; genre pages (All / Movies / Shows); and a Favorites page.
- **Search:** results grouped by Movies, Shows, Episodes and People as you type.
- **Requests (optional, with Seerr):** search also finds titles the server doesn't have, with a title page and a request dialog; home rows for My Requests, Trending, Popular and Coming Soon. Requests are filed as the signed-in user, so their Seerr permissions and quotas apply.
- **Request progress (with Seerr):** each of your requests says where it stands (Pending, Queued, Downloading, Ready, Declined or Failed) on its posters in every row and on its title page, with a progress bar and the time left while it downloads (from Radarr's and Sonarr's queues, when Seerr is connected to them); a show counts its episodes. **My requests** in the account menu lists them all, newest first, with a search box and a filter chip for each of those words that some request shows; a title page's status opens it at that request, and a pop-up says when one is ready to watch (once, on any of your devices). Administrators can switch it to **everyone's requests**, with who asked for each. Lumen checks only while something is in flight and the page is visible.
- **Top 10 this week (optional):** ranked "Top 10 Movies" and "Top 10 Shows" home rows of what Trakt's users watched most this week (with a free Trakt API key in Lumen's settings), or Seerr's trending titles without one. Titles on the server open and play like any card; with Seerr, the rest can be requested right from the row.
- **Top charts and Trakt rows (optional, with a Trakt key):** a **Top charts** page, opened from a Top 10 row's title, ranks Trakt's 100 most watched movies or shows of the week, month, year or all time, each with its true Trakt rank. Home sections add **Box Office** (this weekend's US top 10), **Most Anticipated** and **Trending** movies and shows, and **Trakt list** (any public list, by its address). Titles on the server open and play; with Seerr, the rest can be requested in place. The key stays on the server; Lumen only reads Trakt's public charts and lists.
- **Player:** Lumen's controls over Jellyfin's own video player (quality, audio and subtitle tracks, speed, next episode, picture in picture, AirPlay). Playback itself stays Jellyfin's.
- **Quick Connect with a QR code:** "Use Quick Connect" on the sign-in page shows the code large with a QR code beside it (made for a TV across the room; on a TV it's the sign-in page's main button). Scan it with a phone, or open Lumen → Quick Connect on any signed-in device and type the code, then tap Approve: the TV signs in by itself. The approve page names the account the device will be signed in as (administrators can pick another), warns to approve only a code shown on a screen in front of you, and never approves a code from a link without a tap. If your TVs reach the server by a LAN address your phones can't use, set **Public address for QR codes** in Lumen's settings (General).
- **Skip Intro and next episode:** a **Skip Intro / Recap / Credits / Preview / Ad** button while one plays, or the segment skipped for you with an Undo, as you set it in Jellyfin's Playback settings; and a **next-episode card** as the credits start, with a countdown, Play now and Watch credits. Needs segment data on the server: see [Skip Intro and credits](#skip-intro-and-credits).
- **Sign-in and settings:** Jellyfin's sign-in page and its user settings pages wear Lumen's look (the forms stay Jellyfin's; Quick Connect there is Lumen's own, above), and "Add to Home Screen" installs with Lumen's icon.

It is a single, self-contained server plugin, with no other plugins required. Whenever anything goes wrong, Jellyfin's stock UI takes over automatically.

## Requirements

- Jellyfin **12.1 or newer** (tested on 12.4: CI on every change, plus a weekly run against 12.1 and the latest build in Chromium, Firefox and iPhone WebKit, and against the unstable build in Chromium; the list is in [`client/src/compat/tested-jellyfin.json`](client/src/compat/tested-jellyfin.json))

## Install

1. Dashboard → Plugins → Manage Repositories → **+**, then add
   `https://raw.githubusercontent.com/ahappysloth/jellyfin-plugin-lumen/main/manifest.json`.
2. Dashboard → Plugins → Catalog → **Lumen** → Install. Restart Jellyfin.
3. **Lumen**, under Plugins in the Dashboard's sidebar, to configure the hero and home sections.

To update, use **Check for Lumen updates** on the Plugins page (or **Check for updates** on Lumen's page). It reads
Lumen's releases on GitHub straight away (no waiting for Jellyfin's daily plugin update task), installs the new version
through Jellyfin's own installer, and offers to restart Jellyfin to load it.

The **Storage** card on Lumen's page shows where the space goes, to help decide where re-encoding or a Radarr/Sonarr
profile change would save the most: the total size and file count, each library, the split by video
codec (H.264, HEVC, AV1, other) and resolution (SD, 720p, 1080p, 4K), HDR, the 15 biggest movies and series, and the
usual re-encode pool, "H.264 at 1080p and above". It only reads Jellyfin's library database and never changes a file.
Every version of a title and every part of a multi-part one (cd1, cd2) counts; trailers, extras and videos outside the
libraries (channel plugins) don't; .strm and remote files, and files Jellyfin hasn't measured yet, are counted as "size
unknown". The numbers are computed in the background and kept for 10 minutes (**Refresh** recomputes them).

The **Optimize** tab can do the re-encoding itself. It is off until you turn it on. The Storage tab shows a short
summary (whether it is on, and about what it would save) with a button to open it.

**Re-encoding is lossy, not lossless.** The video is compressed a second time, so every optimized file loses some
picture detail; how much shows depends on the video (film grain and dark scenes lose the most) and can't be known
before it's encoded. Lumen's checks cover the file's size, length, frames, tracks and that it decodes, not how the
picture looks. Watch an optimized file before its original is deleted: until then Undo puts the original back.

- **What you'd save** is an estimate from Jellyfin's library for the format, quality and data rates you pick: the files that would be
  re-encoded, about how much smaller they'd be, and the files left alone and why (already HEVC, HDR, under 200 MB…).
  It reads no file and changes nothing.
- **Format**: HEVC (smallest; H.264 and older video is re-encoded) or H.264 (plays on everything; only older formats
  are re-encoded). **Encoding method**: Automatic (the graphics card Jellyfin transcodes with when a test encode on it
  works, otherwise the processor), Graphics card or Processor.
- **Files to optimize**: by default (Recommended), video that runs at more than 8 Mbps at 1080p, 16 at 4K or 4 at 720p
  and smaller. That's about where streaming services stop: a file under it already plays well nearly anywhere, and
  re-encoding it costs detail for little space. Pick fewer files (over 12 and 25 Mbps), more (over 5 and 10), any file
  that would shrink, or **Custom** for your own numbers. Only the video's rate counts, not the soundtracks' (one Jellyfin knows no
  rate for counts as video). A file you ask for yourself (**Redo**, **Try again**) is optimized whatever its rate, and so is one a
  run was stopped on.
- **Quality**: Standard (smallest files, the default), Higher or Highest. On nine films and episodes, from H.264 to
  HEVC on the processor, files came out 25–75%, 5–65% and up to 55% smaller, with a picture score (VMAF, the original
  being 100) of about 93, 94 and 95. Fine texture in dark scenes gains the most from a higher one. The higher the
  quality, the more files come out no smaller, and those stay as they are; choose a lower one later and those
  over the data rate are tried again. Files already optimized are left alone: to redo one made in the same format whose original is kept, press
  **Redo** on it under Activity. Its original is put back, and a run starts with it once Jellyfin has noticed, about a
  minute later.
- **Libraries to optimize**: only files in the libraries you turn on are optimized, and with none turned on nothing
  is (the page won't save the optimizer switched on that way). A library added to Jellyfin later stays off until you
  turn it on. Before any is on, "What you'd save" is for every library, and each library's row says what it would
  save. The choice only narrows what a run takes up: Undo, deleting kept originals and putting an interrupted file
  right work for every file already optimized, whatever is turned on. Saving a different choice ends a run under way.
  A file whose folder has been moved out of the libraries turned on is left alone, and a chosen library that's since
  been deleted from Jellyfin stays listed until you turn it off. Jellyfin knows a library by its name: one renamed
  counts as a new library (off), and one deleted and added again under the same name is the same library (still on).
- Turned on and saved, a run starts every night at 2:00 as Jellyfin's "Optimize library" scheduled task (change the
  time there), or from **Start now**. It takes one file at a time with Jellyfin's own FFmpeg at low priority, and
  starts no new file while anyone is watching. Only the video is re-encoded: audio, subtitles and chapters are kept
  (data tracks such as camera timecode are dropped). Closed captions carried inside the video, as in some TV
  recordings, are kept by the processor and by NVIDIA and VAAPI cards; Apple's encoder loses them in HEVC, and Intel
  Quick Sync and AMD's own encoder are untested. Lumen looks for them in five short stretches of the original before
  the encode (in all of it, where one of those shows no picture), and when it finds some, in the new file: where the
  graphics card lost them, the processor makes the file instead, and with **Graphics card** chosen the original stays
  as it is. Captions only outside those stretches aren't noticed. HDR, Dolby Vision and interlaced video are never touched (checked
  again on the file itself just before it's encoded, in case Jellyfin's record of it is out of date), and neither is
  an MP4 with subtitles a re-encoded MP4 couldn't keep (Blu-ray picture subtitles; DVD ones are kept), nor a DVD-style
  file (VOB, MPG) or disc image, in which FFmpeg can miss a track that starts late.
- Each new file is written out of Jellyfin's sight, then checked: it must be readable, have the same picture size and
  running time, video that runs as long as the original's (by its length, and by a count of its frames against the
  original's: an original whose frames can't be counted is left as it is), and every audio and subtitle track, and
  decode from start to end without errors. Then its size on disk is compared with the original's. **Only a file that passes every check
  and is smaller takes the original's place.** One that is bigger, the same size, or whose size can't be read is
  discarded and the original left exactly as it was. So is an original with video FFmpeg can't fully read: a new file
  would be missing those frames.
- **Originals** are kept until you delete them (the default), or for the number of days you choose. The days count from
  when each file was optimized, so choosing them later covers the originals already kept too: before saving, Lumen says
  how many are past them, and the next run deletes those. An original moves
  to a hidden `.lumen` folder inside the same library folder, and **Undo** puts it back. Space is only freed once the
  original is deleted: until then each optimized file takes up extra space, so the library grows first. Lumen
  starts a file only if its disk would still have 5% free with a new file as big as the original on it (at least
  512 MB, at most 50 GB); one there's no room for waits, and the run says how many are waiting. It looks once, before
  the encode, and can't where the system doesn't say how big the disk is (as for a Windows network share, or a network
  mount that answers 0). A file whose disk fills up during the encode is tried again later. Lumen deletes an original by itself
  only while its smaller optimized file is still in place. Lumen notes a
  fingerprint of both files (their size and samples taken from start to end, not every byte) when it swaps them,
  and afterwards moves or deletes either one only if it still matches: a different file at the same path, even one
  of the same size, is left alone.
  If an optimized file is no longer where Lumen put it (the title was deleted, or renamed by an upgrade), Lumen never
  deletes its original, which may be the only copy: **Undo** puts it back in the library, making the title's folder
  again if it has gone too (but not inside, or into, a folder with nothing else in it, which is how a drive that's
  offline looks: Undo says so, and works once the drive is back, or once the folder is there with any file in it).
  If something else replaces an optimized file (an upgrade by Radarr or Sonarr, or an edit), Undo no longer applies
  (pressing it does take back an agreement to delete that original)
  and Lumen never deletes that original by itself; **Delete kept originals** names those titles and their files (ten at
  a time) and asks about them separately, since Lumen hasn't checked the file that's there now. Only the ones named
  are deleted, and not at once: Lumen keeps each one more day, then deletes it at its next nightly run only if the
  file you were asked about is still the one in the library. Until then **Keep them after all** takes it back, and "delete after" leaves them alone for at least 7 more days (if
  Lumen can't save that to its history, it leaves a `keep-…` note in that library folder's `.lumen` folder instead,
  or tells you when it can't do that either, and deletes nothing held while its history can't be written); and
  if that file goes missing or changes in the meantime (an import that fell through), the original is kept, and
  once nothing is in its place Undo can put it back. Keep the ones you're asked about and the next ask moves on to the ones after them.
  Where an **Undo** couldn't put an original back, or one listed as deleted turns up again (its disk was away),
  "delete after" leaves that original alone for at least 7 more days, and Activity says until when. While Lumen's
  history can't be written, "delete after" deletes nothing.
  Where `.lumen` is on a different disk from the file, a move is a copy (so that disk briefly holds the new file and
  the original, which the check for free space doesn't allow for), and the first file is removed only once the
  copy is whole and safely on that disk (on Linux and macOS; on Windows, keep a library folder on one volume).
- **Optimized files go** in place of the originals, or in another folder: then your library isn't touched at all, and
  the copies are counted apart from space saved, since nothing is freed until you use them instead. While they go to
  another folder, no original is deleted after a number of days: ones kept from before stay until you delete them. A
  saved choice this version doesn't know (after going back to an older one, say) stops the run, before it optimizes
  anything or deletes an original for its age, until you choose again. Originals you agreed to delete still go.
- **A file that isn't MKV or MP4 gets a new name.** M4V and MOV come back as `.mp4`, and anything else (AVI, WMV,
  MPEG-TS) as `.mkv`, which can hold what those can't. In place of the original, that is a new path: Jellyfin, Sonarr
  and Radarr see the old file gone and another beside it, so Jellyfin lists it as a new item, and what was tied to
  the old one (its place in a playlist or collection, the date it was added) may not come with it. **Undo** puts the
  original back under its own name.
- **A file with a hard link elsewhere frees nothing yet.** Where a library file is a hard link to a download client's
  copy (the usual Sonarr and Radarr setup while a download is seeding), the original's data stays on the disk through
  that other link even after its kept original is deleted, so the optimized file is extra space until the download's
  copy goes too. Lumen doesn't look for such links: the savings it shows go by the files' sizes.
- **Compare with original** shows what optimizing did to the picture, before you delete the original: about 20 seconds
  of both versions, playing together, and a press on the picture (or on **Original** and **Optimized**) switches between
  them on the same frame. Pause to look at one frame, or move the slider to another part of the film. It's in a title's
  **More** menu and on its row in Activity (**Compare**), for administrators only, and only while the original is still
  there. It isn't on TVs. Jellyfin's FFmpeg converts both versions the same way into one short video any browser plays, without sound, so
  what you see is very close to the files but not exact. A picture wider than 1080p's is shown smaller, or, with **Full
  detail**, its middle at its real size. Nothing is converted until you ask, one clip is made at a time, and it's
  deleted from Jellyfin's cache once it's been sent. Neither file is changed.
- **Activity** has one row for each file, saying how it stands now, with its earlier attempts folded away under it (the last few, and any that can still be undone).
  Files that failed come first, under **Needs attention**. Above them it says what the optimized files took before and
  take after (those files only, not the whole library), and how much less, or for now more, the disk holds for it. A file that failed or saved nothing isn't tried again unless you press
  **Try again** (or, where it saved nothing and is over the data rate, choose a lower quality); one a run was stopped on, or where FFmpeg didn't start or hung, or whose checks couldn't be run, is
  tried again by itself, after the files not yet tried. After three such tries in a row Lumen waits a week before trying that file again (**Try again**
  ends the wait). If no encoder it could use works any more part-way through a run (a driver updated under Jellyfin, say),
  the run stops and says so, rather than fail every file left. Where Lumen can't use its folder in one library
  folder (it can't be written to, say), that folder's files wait for the next run, which the run says, and the others are optimized. **Undo**
  and **Delete kept originals…** keep working with the optimizer turned off. Turning it off and saving ends a run: an
  encode is stopped at once, and the file it was on is left as it is unless its swap had already begun. Saving
  another format, encoding method, quality, data rate or place for optimized files ends a run the same way, and the next run goes by the
  new settings. A run that is deleting originals past their days deletes no more after the one it's on once you save
  other days or turn the optimizer off. If Jellyfin
  stops while a file is being swapped, the next run settles it before doing anything else, even with the optimizer
  off: the swap is finished if the new file had arrived whole, and the original is put back if it hadn't. An **Undo**
  that was cut off is finished the same way. If the file was directly in the folder of a drive attached inside your
  library, and that drive is offline by then, the original stays where it's kept and goes back at the next run after
  the drive returns. Only a leftover Lumen can show to be its own (byte for byte the start of
  the file it was moving, or an empty file) is deleted to do that; with any other file in the way, the card says
  where the original is instead. Where a power cut leaves the same original in two places and the two differ, both are
  kept, and the card asks you to delete the one that doesn't play. Beyond that settling, a nightly run with the optimizer off changes no file but
  one kind: an original you agreed to delete, once it has been held its day, is still deleted. It also
  corrects a result that says an original is gone when its disk was only offline (so does running "Optimize
  library" from Jellyfin's Scheduled Tasks).
- Lumen doesn't encode, move or delete through a `.lumen` folder (or a folder in it) that is a link to another
  folder: make it a real folder, or choose another folder for the optimized files.

Have a backup before turning it on for a whole library, as with anything that rewrites media. If Sonarr or Radarr
manage the same files, they may see a re-encoded file as changed, or as a new file where its name changed.

## Where Lumen appears

Lumen changes Jellyfin's *web* interface, so it appears wherever that interface runs:

| Client | Lumen |
|---|---|
| Desktop and mobile browsers | ✅ |
| Official Jellyfin iOS and Android **mobile** apps | ✅ |
| Jellyfin Media Player / desktop app | ✅ |
| LG webOS, Xbox | Best effort (not regularly tested) |
| Samsung Tizen app | ❌ (it ships its own copy of the web interface) |
| Android TV / Google TV, Apple TV (Swiftfin), Roku, Infuse, Streamyfin | ❌ (native apps) |

For Android TV and Google TV, the separate [Lumen TV prototype](tv/README.md) opens the server’s web interface in the TV layout. It uses the web player. The experimental [Lumen Native app](native-tv/README.md) runs alongside it and uses a native Android TV interface and player.

The oldest browsers Lumen is built for are Chromium 68 (LG webOS 5) and Safari 13. On webOS 6 (Chromium 79) and webOS 5 it should load, untested. webOS 4 (Chromium 53) and older can't run it: their browser predates the JavaScript Lumen is written in, so its scripts never start and Jellyfin's own interface shows instead.

## Trailer previews

With **Play muted trailer previews** on (Lumen settings → Banner; on by default), a title's trailer plays muted behind its hero slide and behind its details page, a few seconds after the page shows, with the backdrop in its place until then. Pause stops it, and it doesn't play at all for someone whose device asks for reduced motion. Scrolled out of view (or left in a background tab) it pauses, and carries on where it was when it's back; one away for a minute starts again after the delay.

- **Local trailers.** A trailer file next to the title (Jellyfin's `-trailer` suffix or `trailers` folder) plays from your server. This is all Lumen uses unless you turn on the next setting.
- **Online trailers.** With **Use online trailers when there's no local one (IMDb, then YouTube)** on (off by default; it was "Use YouTube trailers" before 0.6.0, and a server that had that on has this on), a title without a local trailer plays its trailer from IMDb, else from YouTube. A local trailer always wins. Seerr's title pages (titles you can request) play one behind their header too, with the same Pause and Mute.
- **IMDb trailers.** Lumen looks the title up on IMDb by the IMDb id in its metadata (for a Seerr title, the one Seerr has) and takes its trailer's 720p MP4 (else 480p, else 1080p), and its 1080p MP4 besides, preferring a trailer of a minute or more to a short teaser and never a clip. The browser plays the 1080p file where the banner needs it (phones, desktops, TVs) and the 720p one in a small window or with the browser's data saver on, straight from IMDb's video servers in a plain video, as it plays a local trailer: it starts within a second or so, also in the TV layout, and nothing is stored on or streamed through your server. Lumen remembers each title's answer for everyone until shortly before IMDb's link expires (a day at most), and only ever passes on a link to IMDb's video servers.
  - **Privacy:** the viewer's browser loads the video from `imdb-video.media-imdb.com`, which sees the viewer's IP address and your server's address. Your server asks IMDb's API (`api.graphql.imdb.com`) for the link, as IMDb's own website does. Nothing is asked of IMDb while the setting is off or for titles with a local trailer, and nothing is loaded until a few seconds before a trailer is due to play (it loads during the wait, so it starts as the wait ends).
  - IMDb's API is the one its website uses, not a published one, and IMDb says its data is for personal, non-commercial use. If IMDb stops answering, the settings' Health tab says so, and titles play their YouTube trailer meanwhile.
- **YouTube trailers.** For a title IMDb has no trailer for (or no IMDb id), Lumen takes the trailer link Jellyfin's metadata already has for the title (from TMDB); if there's none and Seerr is set up, it asks Seerr for the title's trailer (or teaser) by its TMDB id and remembers the answer for a day.
  - **Privacy:** the viewer's browser loads YouTube's player from `youtube-nocookie.com` for each such trailer, so YouTube sees the viewer's IP address and your server's address. Nothing is loaded from YouTube while the setting is off, for titles with a local trailer, or before a trailer is about to play.
  - The player is YouTube's own, in a frame that takes no clicks, taps or keys, so none of YouTube can be opened from it. It shows its title and buttons for its first seconds, which Lumen keeps behind the backdrop: the trailer loads a few seconds ahead of "Seconds before the trailer starts" (but only once a title has been up for a second) and appears about 4 seconds in. So on the home banner, a slide whose YouTube trailer has started playing stays up until the trailer ends, as with "Let trailers finish". Pausing brings the backdrop back; playing again resumes where it was.
  - A trailer whose owner doesn't allow embedding, one that was removed, or a browser that can't reach YouTube (an ad blocker, a strict network) leaves the backdrop, with no error.
  - Not in the TV layout, which shows the backdrop only: YouTube's player is heavy for a TV's processor and doesn't support browsers as old as some TVs'.
  - Behind a proxy that sends a Content-Security-Policy, allow the frame: `frame-src https://www.youtube-nocookie.com`.

## Install as an app

Added to a phone's home screen, Jellyfin opens as **Lumen**: its name and icon, full screen with no browser bars, on Lumen's dark background. While Lumen is on, the server's page offers Lumen's web app manifest, icons and app tags in place of Jellyfin's; switch Lumen off and Jellyfin's come back.

- **iPhone and iPad (Safari):** open your server, tap Share, then **Add to Home Screen**. The app runs full screen, with the status bar over Lumen's dark page.
- **Android (Chrome):** open your server, tap ⋮, then **Add to Home screen** or **Install app**.

**Already have an icon on your home screen?** A home screen keeps the name and icon an app was added with. Remove the old one and add it again to get Lumen's. Your sign-in carries over on Android; on an iPhone, each home-screen app keeps its own sign-in, so sign in again in the new one.

The app is called "Lumen". To name it after your server instead, turn on **Name the home-screen app after this server** in Lumen's settings (then re-add the icon). The official Jellyfin mobile apps aren't affected: they load the same page but don't install it.

## Notifications

With Seerr set up, each user can turn on **Notify me when requests are ready** on a device, in My requests or on their profile page: a notification says when something they requested is ready to watch, even with the app closed, and a tap opens it.

- **iPhone and iPad:** notifications work in the Home Screen app (above), on iOS 16.4 or later. In a Safari tab, Lumen says so instead of showing the switch.
- **Elsewhere:** Chrome, Edge, Firefox and Safari on a computer or on Android. Not on TVs.
- The server must be reached over **https** (browsers have no notifications on plain http, except `localhost`), and must itself be able to reach the browsers' push services over https.
- If a device's push service can't be reached, Lumen tries a few more times over some minutes; if no device could be told, the request shows as the pop-up in the app instead.
- Lumen asks Seerr every 2 minutes on behalf of users with notifications on (every half hour about requests that have only been waiting, for approval or a release, for over a day). To hear at once, add Seerr's webhook: Dashboard → Plugins → Lumen → Requests → Notifications shows the address and secret to enter in Seerr (Settings → Notifications → Webhook, with "Request Available" ticked).
- A notification's text is encrypted for the one device; the push service that relays it can't read it.

## Running alongside other plugins

Lumen injects its own script, lists itself as a jellyfin-web plugin in `/web/config.json` (this is how it gets Jellyfin's player), and hides only the stock pages it replaces (home, details, the Movies, Shows and Collections libraries, genre lists, Favorites, search and the settings menu) while it shows its own. It can run next to plugins that use the File Transformation plugin, but plugins that also redesign the home screen will be hidden while Lumen's home is showing. If you use one of those, turn off "Replace the home screen" in Lumen's settings.

Links Lumen shares carry a couple of extra URL parameters that Jellyfin's own pages ignore: a Seerr title opens as `#/home?title=movie-<id>`, and the Collections library as `#/list?parentId=<id>&collectionType=boxsets`. Where Lumen isn't active (switched off for that user or page, or after a failed compatibility check), the same link shows Jellyfin's home or its plain list of the library instead.

## Reverse proxies

- **Content Security Policy.** Lumen adds two small inline scripts to Jellyfin's `index.html`: one registers Lumen's jellyfin-web plugin, the other makes its loading screen and the restyled sign-in, settings and Dashboard pages appear before the page paints (it links those pages' stylesheets where they're used). A proxy that sends a CSP with `script-src 'self'` blocks them: Lumen still loads, but without the loading veil, the restyled sign-in and Dashboard pages and jellyfin-web dialogs, and Lumen's Quick Connect screen on the sign-in page (jellyfin-web's own dialog shows instead) (and, rarely, jellyfin-web logs "failed loading plugins" when it reaches Lumen's plugin before Lumen's main script has registered it). Either allow `'unsafe-inline'` for scripts, or add both scripts' hashes. The browser console's CSP errors show the exact `'sha256-…'` values to add; they change with every Lumen release, and the second also with the "Restyle Jellyfin's sign-in, settings and Dashboard pages" setting (from a checkout, `cd client && npm run build && npm run guard-hash` prints all three). Lumen's tab icon and a few images are `data:` URLs, so `img-src` needs `data:` too.
- **Online trailers.** With "Use online trailers when there's no local one" on, an IMDb trailer is a video from IMDb's servers: a CSP needs `media-src https://imdb-video.media-imdb.com`. A YouTube trailer plays in a frame from YouTube: a CSP needs `frame-src https://www.youtube-nocookie.com` (see [Trailer previews](#trailer-previews)). Without them the backdrop just stays.
- **Fonts.** Except on Apple devices, which use their own system font, Lumen's pages use Inter, which Lumen serves itself from the same server (`/Lumen/Assets/lumen-font-*.woff2`). A CSP needs `font-src` (or `default-src`) to allow `'self'`.
- **Notifications.** Lumen's service worker is `/Lumen/Push/sw.js` (under the base URL, if any). Browsers fetch it without signing in, so a proxy with its own login must let it through; a CSP needs `worker-src` (or `script-src`) to allow `'self'`. Nothing else about notifications passes through the proxy: the server sends them to the browsers' push services itself.
- **Installing to a home screen.** Phones fetch the app's manifest (`/Lumen/Manifest`) and icons (`/Lumen/Assets/lumen-icon-*.png`) without signing in, so a proxy that asks for its own login must let those through, as it does `/web/`. With a base URL they're under it (`/jellyfin/Lumen/Manifest`). Lumen adds no inline content for this: the manifest and icons come from the same server, so a CSP only needs `manifest-src` (or `default-src`) to allow `'self'`.
- **Caching.** Leave the caching headers of `/Lumen/` and `/web/` as Jellyfin sends them. Lumen's versioned files are cached for a year by their own headers, and its unversioned ones are sent `no-cache` so an update shows at once; a proxy that gives every `.js` and `.css` a long lifetime (Nginx Proxy Manager's **Cache Assets**) keeps browsers on the old Lumen after an update. The settings page's Health tab checks for this ([Health check](#health-check)).
- **jellyfin-web served by the proxy.** Lumen adds itself to the web client that Jellyfin serves (`/web/`). If your proxy serves its own copy of jellyfin-web (with Jellyfin's hosted web client turned off), nothing injects Lumen into it, and the stock UI is shown. Serve `index.html` and `config.json` from the same place: Lumen lists its plugin in `config.json` only alongside the `index.html` that defines it.

## Playback tips

Under **Settings → Audio and subtitles** (on phones, **Me → Audio and subtitles**), pick an audio language or **File default**. Turn off **Remember audio choices** to prefer the language even when a title has a remembered track. For subtitles, pick a language, **Jellyfin default** or **Off**. You can still change tracks in the player. Saving a subtitle choice turns off Jellyfin’s remembered subtitle selections.

These preferences belong to your Jellyfin profile. Clients that choose their own tracks can override them. Lumen leaves all streams and file flags intact.

Administrators can turn on **Set defaults for new accounts** in Lumen’s settings. The suggested defaults are English audio and subtitles off. Saving affects future accounts. **Apply to existing accounts** separately replaces everyone’s preferences once, after confirmation.

Lumen starts playback in Jellyfin's own player, so codecs and transcoding behave exactly as they do without it. For smooth playback:
- enable hardware transcoding (Dashboard → Playback → Transcoding)
- prefer clients that direct-play your files

When a device's video decoder fails as a title starts, Lumen has Jellyfin send a converted video instead, once, from the same place with the same audio and subtitles. When a title still won't play in the web player, Lumen says what failed and offers **Copy details**: the playback method, codecs, the browser's error and whether another stream was tried. The copied report leaves out titles, addresses, paths and sign-in details. Administrators see the problems devices report, with user and title, under **Dashboard → Plugins → Lumen → Playback** and in Jellyfin's log as `Playback problem`. [Playback diagnostics](docs/playback-diagnostics.md) explains what Lumen can and can't see on each client.

## Skip Intro and credits

Lumen's player draws its own **Skip** button and **next-episode card** from Jellyfin's *media segments*: the parts of a file the server knows as an intro, a recap, credits (outro), a preview or a commercial.

- **Most files carry no segment data on their own**, and Jellyfin doesn't find intros by itself. Install a segment provider plugin: **[Intro Skipper](https://github.com/intro-skipper/intro-skipper)** finds intros and credits by comparing a season's episodes (a large library takes a while to analyse), and **[SkipMe.db](https://github.com/intro-skipper/skipme.db-plugin)** adds crowd-sourced times. **[Skip Intro: setting up Intro Skipper and SkipMe.db](docs/skip-intro-setup.md)** walks through installing them, turning them on per library, and checking it worked. Any other provider works too: Lumen shows whatever segments the server has for a title.
- **Chapter names help.** A file whose chapters are named "Intro" or "Opening" (and "Credits" or "Ending") tells a provider that reads chapter names where those parts are, with no analysis needed.
- **What each segment does is your setting**, per user and per device, in Jellyfin's own **Settings → Playback → Media Segment Actions**: *Ask To Skip* shows the button, *Skip* skips it for you (Lumen says "Skipped intro" with an **Undo**), and *None* does nothing. Out of the box, intros and credits ask and the rest do nothing.
- **The next-episode card** comes up as the credits start (or for the last 30 seconds when the server has no credits for the episode). With *Play next episode automatically* on (Settings → Playback) it counts down from 10 and starts the next episode in the credits' place; **Watch credits** puts it away. With that setting off it has no countdown, only the buttons. *Show next video info during playback* off hides it. The episode you leave from the card counts as watched. The card is for the next episode in the play queue: the last one queued has none.
- **Watch together:** in a group nothing is skipped or started for everyone by itself. The card has no countdown, and a segment set to *Skip* gets the Skip button instead; a press is yours, for the group.
- With no segments for a title there is no button, and if Lumen can't read the segments or your settings, Jellyfin's own skip prompt and up-next card show as before.

## Health check

Lumen's settings page (Dashboard → Plugins → Lumen) has a **Health** tab: a list of checks that Lumen is set up and working, each marked **OK**, **Warning**, **Problem** or **Not applicable**, with what's wrong in plain words and a button to the setting that fixes it. The tab shows a count when something is a problem. The checks run when the settings page opens and after a save (the server keeps them for a minute otherwise; **Run checks again** runs them all afresh), and each has a few seconds at most, so the page stays quick while Seerr or Trakt is down.

- **Server:** the Jellyfin version is one Lumen has been tested with; whether a Lumen update is out; and whether **Dashboard → Branding → Custom CSS** is set. Jellyfin adds that CSS to Lumen's pages too, so a theme made for Jellyfin's own pages (Ultrachromic, say) can change Lumen's fonts, blur its dialogs, and slow every page's start with stylesheets it loads from other sites.
- **Proxy and network:** whether a reverse proxy or CDN changes how long browsers keep Lumen's files. Lumen sends its unversioned files with `Cache-Control: no-cache` so an update shows at once; Nginx Proxy Manager's **Cache Assets** replaces that with a 30-day lifetime for anything ending in `.js` or `.css`, and browsers then keep running the old Lumen after an update. The page fetches a small test file (`/Lumen/Assets/cache-probe.js`) and compares the headers it receives with the ones Lumen sent. Turn off Cache Assets for Jellyfin's host, or leave the caching headers of `/Lumen/` and `/web/` as Jellyfin sends them. It also checks the page came over HTTPS (installing Lumen as an app needs it); on localhost or a LAN address that's only a note.
- **Requests (Seerr):** Seerr is set up, answers, and takes the API key; and it has a Radarr and a Sonarr server (Settings → Services), without which requests aren't downloaded and Lumen has no download progress to show.
- **Notifications:** the job that sends "ready to watch" notifications is running; this address is HTTPS, which browsers need to turn them on (and on an iPhone or iPad, the Home Screen app); how many devices have them on; how the last one sent went; and whether Seerr's optional webhook calls Lumen with the right secret and **Request Available** ticked. Not applicable while requests are off. No key or secret is shown or copied.
- **Trakt:** the key works, and when the last Trakt list loaded (or why it failed).
- **Skip Intro:** see below.
- **Quick Connect:** it's on (Dashboard → General); whether the **Public address for QR codes** is set, or what phones get without it; and whether that address answers as this server. A browser can only check an address other than the page's own when that server lets it, so otherwise the row says it can't check from here.
- **Devices:** each browser or app where Lumen's compatibility check failed since Jellyfin started: which device and browser, what broke, what Lumen did instead, and whether updating Jellyfin, Lumen or the browser would help. **Technical details** has the raw check ids.

**Copy report** copies a plain-text summary for a bug report: the Lumen and Jellyfin versions, every check's status and message, and the device failures. It holds no keys, tokens or addresses: settings appear only as "set" or "not set", and anything shaped like an address or a key is taken out.

### Skip Intro

Jellyfin knows where an episode's intro is only from *media segments*, which a plugin has to find. The Health tab checks that **[Intro Skipper](https://github.com/intro-skipper/intro-skipper)** or **[SkipMe.db](https://github.com/intro-skipper/skipme.db-plugin)** is installed and running; that each TV library lets them run (each library's options in Dashboard → Libraries, under **Media segment providers**: the tab names the libraries where one is off); and how many episodes have an intro so far ("1,204 of 3,310 episodes"). Intro Skipper analyses a season's audio in a scheduled task, so a large library fills in over time; SkipMe.db adds intro times other people have marked. Its **Skip Intro setup guide** button opens **[Skip Intro: setting up Intro Skipper and SkipMe.db](docs/skip-intro-setup.md)**.

## Troubleshooting

If Lumen doesn't appear:
1. Hard-reload the page.
2. Open Dashboard → Plugins → Lumen → **Health**. Its **Devices** section lists browsers and apps where Lumen fell back to Jellyfin's own pages, and why, in plain words. **Copy report** gives a summary without keys or addresses to paste into a bug report.

Privacy note: local trailer previews (like stock Jellyfin media URLs) carry your access token in the request URL, so if you run a reverse proxy, redact the `ApiKey` query parameter from its access logs. Online trailer previews, if you turn them on, load IMDb's videos or YouTube's player in the viewer's browser (see [Trailer previews](#trailer-previews)).

## Development

Works on macOS and Linux, including WSL2. See [docs/development.md](docs/development.md) for the full guide.

- **Docker only:** `./scripts/docker-dev.sh` builds everything in containers and starts Jellyfin with Lumen at http://localhost:8096, which other devices on your network can also reach. Use `docker-dev.sh e2e` to also run the end-to-end tests, or `docker-dev.sh test` for the unit tests.
- **Native:** with Node 24 installed, run `./scripts/setup-dev.sh` once. It installs the .NET 10 SDK, a portable Jellyfin and ffmpeg into your home directory, with no sudo or Docker needed. Then `./scripts/dev.sh` builds the plugin and (re)starts the dev server at http://localhost:8096.
- Client tests: `cd client && npm ci && npm test`. Server tests: `source scripts/env.sh && dotnet test`. End-to-end tests: `./scripts/e2e-local.sh`.

## License

GPL-3.0. See [LICENSE](LICENSE).

Lumen's interface font is [Inter](https://github.com/rsms/inter) 4.1, Copyright (c) 2016 The Inter Project Authors, under the SIL Open Font License 1.1 (see [client/src/assets/fonts/LICENSE-Inter.txt](client/src/assets/fonts/LICENSE-Inter.txt)). Lumen ships a subset of it (`client/scripts/subset-inter.sh`).

Lumen's icons are [Lucide](https://lucide.dev)'s, under the ISC license (some of them from Feather, MIT). See [LICENSES/lucide.txt](LICENSES/lucide.txt), which the plugin also carries inside its DLL.

The library optimizer adapts logic from [Optimisarr](https://github.com/Jellman86/optimisarr), Copyright (C) 2026 Optimisarr contributors, under the GPL-3.0: which files, from which of theirs, and what was changed are in [LICENSES/optimisarr.txt](LICENSES/optimisarr.txt), which the plugin also carries inside its DLL.
