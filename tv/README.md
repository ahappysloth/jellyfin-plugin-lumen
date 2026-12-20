# Lumen TV prototype

Lumen TV opens the web interface served by your Jellyfin server in a full-screen Android WebView. It selects the TV layout before Jellyfin starts. Your server supplies Lumen and its web player, so plugin updates also update the TV interface. The official Jellyfin app can stay installed.

## Try it on Android TV

1. Enable Lumen on your Jellyfin server and check that the TV can reach it. For HTTPS the TV must trust the certificate.
2. Use [Downloader by AFTVnews](https://play.google.com/store/apps/details?id=com.esaba.downloader) on the TV to open the direct link to the signed `Lumen-TV.apk` release asset. Alternatively, open the APK on a USB drive with a TV file manager. Grant that app permission to install unknown apps if prompted and turn the permission back off afterward. The original debug prototype needs to be uninstalled once if Android reports a signing conflict. This clears its saved server and sign-in.
3. Open **Lumen TV**. Check the discovered server’s name and address and press **OK** to connect. If it’s missing, choose **Search again** or enter the address including any base path and choose **Connect**. If Quick Connect is enabled, press **OK** on the highlighted button to sign in from another device.
4. Try the directional pad, OK and Back. Hold Back to change servers. Changing the address keeps each server's web session, so sign out first on a shared device.

**Automatic discovery.** Setup sends a [Jellyfin discovery broadcast](https://jellyfin.org/docs/general/post-install/networking/#port-bindings) on UDP 7359 and retries once if no server answers. The search ends within about three seconds or when you leave setup. Only addresses matching the responding private IPv4 host are listed. Use manual entry for hostnames, reverse proxies on another host or networks that block broadcasts. A working web connection on port 8096 can still have discovery blocked. Keep discovery local to your home network.

**Home network connections.** For a server on your trusted home network, enter the full address, for example `http://192.168.1.50:8096`. An address without a scheme uses HTTPS. HTTP is unencrypted and is only accepted for explicit private IPv4 addresses in `10.0.0.0/8`, `172.16.0.0/12` and `192.168.0.0/16`. Use HTTPS for hostnames and remote connections. GitHub update checks and downloads always use HTTPS.

The web player uses the formats supported by Android System WebView. Check direct play, subtitles, surround sound, HDR and resume with your own media. Some files may require transcoding. External sign-in redirects to another site are unsupported.

## Remote controls

- On Home, Left and Right browse a row. Up and Down move between rows and remember your place. Press Left at the first card or Up from the featured title to reach the top menu. Back also brings you to the top menu on Home. Pressing it again keeps you in Lumen. Down returns to your selection. Left and Right highlight menu items. Press OK to open the highlighted item. On Search, press Down to reach the search field. Press the TV Home key to leave Lumen.
- On the featured title, Left and Right move between Play, More Info, Pause and the trailer sound button when available. The bars show progress only. More Info opens with Back selected. Press Down to reach Play.
- In **Continue Watching**, press OK to resume or start the next episode. Other rows open details. When both Continue Watching and Next Up are enabled on the server, unfinished titles come first, followed by the next episode of each remaining show.
- During playback, Left and Right stay in the current row. The top row has Back, Quality, Audio & Subtitles and Settings. Down goes to the timeline, then Play/Pause. Up reverses that path. Live streams without seeking skip the timeline.
- On the timeline, Left and Right preview 10-second steps. Press OK to seek or Back to cancel. Moving to another row also cancels the preview.
- With the player controls hidden, press Down for Play/Pause or Up for **Audio & Subtitles**. Press OK to open the menu with **Off** focused, then OK again to turn subtitles off. Back closes the menu.
- For an episode, choosing **Off** also remembers that choice for this show, user and device in Lumen TV. Selecting any subtitle track clears that preference. This requires WebView storage and a series ID from Jellyfin. Subtitles embedded in the picture cannot be switched off.

## TV app updates

On opening or resuming, the app checks [GitHub Releases](https://github.com/ahappysloth/jellyfin-plugin-lumen/releases) once a day and retries network failures after an hour. Rejected APKs wait until the next daily check. A postponed download is verified again before reuse. Hold Back to return to setup and choose **Check for updates** to check immediately. A check contacts GitHub directly, exposing the TV's public IP to GitHub. It sends no Jellyfin address or credentials.

Lumen looks at the 100 most recent releases, skips drafts and prereleases, and downloads the highest newer TV build. It verifies the size, SHA-256 digest, Android package ID, build number and signing certificate. The download stays in private app storage. The app offers installation on Home or setup and shows a notice elsewhere so playback can continue. Choose **Install**, allow installs from Lumen TV if prompted, and confirm the Android installer. You can revoke the permission afterward. The server plugin updates separately.

## Build locally

Use JDK 17, Android SDK Platform 36, Build Tools 36.0.0 and `zip`. Set `ANDROID_HOME` if your SDK is outside the default macOS location. From the repository root, run `./tv/build.sh`.

The script runs the address, discovery URL and update tests and signs and verifies `artifacts/tv/Lumen-TV.apk` offline. For a brand-new signing identity only, run `./tv/build.sh --init-signing`. It creates a keystore and random passphrase in `~/.local/share/lumen-tv/signing/` outside the checkout. Back up both files securely together. Restore the directory before building on a replacement Mac. Never put it in Git, a release or a served directory.

## Publish a TV build

1. Increase the integer `android:versionCode` and update `android:versionName` in `tv/AndroidManifest.xml`. Build locally with the original signing identity. Test a clean install and an upgrade.
2. On the approved commit, publish a stable release tagged `tv-<versionCode>` with the exact asset name `Lumen-TV.apk`. For build 2 the tag is `tv-2`. Leave **Set as the latest release** unchecked so the latest release remains the Jellyfin plugin. The TV tag does not match the server release workflow's `v*` trigger.
3. Verify that GitHub lists the uploaded APK with a SHA-256 digest. On a TV running the prior build, use **Check for updates** and confirm the displayed build number and installation.

## Reference TV

The target is a Sony BRAVIA 4K VH21 running Android TV OS 12, build `BRAVIA_VH21_UC-user 12 STT2.230505.001.S136682241 release-keys`. Playback and remote behavior on this hardware still need verification. Keep household details in the ignored `tv/DEVICES.local.md`.
