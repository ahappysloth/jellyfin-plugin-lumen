# Lumen Native updates

Signed release builds of Lumen Native check [GitHub Releases](https://github.com/ahappysloth/jellyfin-plugin-lumen/releases) and offer a verified update. Installation always needs the viewer's approval. The updater works like the [Lumen TV updater](../tv/README.md#tv-app-updates). It reuses that updater's download, size and digest checks, but has its own tag, asset, package and install provider. Neither app can install the other's APK, and both can stay installed.

| | Lumen TV (WebView) | Lumen Native |
|---|---|---|
| Release tag | `tv-<versionCode>` | `tv-native-<versionCode>` |
| Asset | `Lumen-TV.apk` | `Lumen-TV-Native.apk` |
| Package | `io.turnal.lumen.tv` | `io.turnal.lumen.tv.nativeapp` |

## How it works

- While `NativeUpdates()` is on screen, the app checks GitHub when it opens or resumes, at most once a day. Network failures are retried after an hour. A rejected APK waits until the next daily check. **App updates** (`NativeUpdatePage`) shows the status and has **Check now** and **Install** actions.
- Lumen reads the 100 most recent releases and skips drafts, prereleases, other tags and incomplete uploads. It downloads the highest newer native build into private storage. Downloads stop at the size GitHub reports, with a 16 MiB maximum. Every request uses HTTPS and only GitHub hosts. Checks send no Jellyfin address or credentials.
- Before Lumen offers an install, it checks the size, the SHA-256 digest GitHub reports, the package ID, that the build number equals the tag, that the APK isn't debuggable and that its single signing certificate matches the installed app's. A postponed download is checked again before reuse.
- **Install** opens Android's installer through a private provider that is only readable through a one-time grant. If needed, Android first asks you to allow installs from Lumen Native. You can turn that off again afterward.
- Debug and benchmark builds use the debug key and never check for updates. Their **App updates** page explains this. Android can't replace a debug-signed install with a signed release, so uninstall the prototype once before you install the first signed release. That also clears its sign-in.

## Build a signed release

Use JDK 17, Android SDK Platform 36 and Build Tools 36.0.0. Run this from the repository root:

```sh
./native-tv/build-release.sh --dry-run   # Tests, then builds and checks the unsigned release APK. No signing.
./native-tv/build-release.sh             # Same, then signs artifacts/native-tv/Lumen-TV-Native.apk.
```

The script signs offline with the existing Lumen TV identity in `~/.local/share/lumen-tv/signing/`, the same one [`tv/build.sh`](../tv/README.md#build-locally) uses. It never creates or replaces a key. If the directory is missing, restore it from your backup. Every Lumen Native release must use this same key or installed apps reject the update. The script refuses a debuggable APK, a different package or an APK over 16 MiB. It prints the tag, size and SHA-256 to publish.

## Publish a Lumen Native build

1. Increase the integer `versionCode` and update `versionName` in `native-tv/build.gradle`. Build with `./native-tv/build-release.sh`. Test a clean install and an upgrade from the previous signed build.
2. On the approved commit, publish a stable release tagged `tv-native-<versionCode>`, for example `tv-native-2`, with the exact asset name `Lumen-TV-Native.apk`. Leave **Set as the latest release** unchecked so the latest release remains the Jellyfin plugin. This tag matches neither the server workflow's `v*` trigger nor Lumen TV's `tv-<n>` tags.
3. Check that GitHub lists the asset with a SHA-256 digest matching the script's output. On a TV with the previous build, open **App updates**, choose **Check now** and confirm the build number and installation.
