# Lumen

- Build the standalone Android TV prototype with `./tv/build.sh`. The script runs Java tests and signs `artifacts/tv/Lumen-TV.apk` using the existing local identity. Never regenerate the release key for an update. See [TV releases](tv/README.md#publish-a-tv-build) for signing and the independent `tv-<versionCode>` tags.
- TV interface changes ship with the Jellyfin plugin. TV focus and navigation styles ship in the initial `lumen.css` stylesheet. The TV menu loads the D-pad handler in the `tvNavigation` chunk. Rebuild the APK only for Android shell changes.
- See [TV setup](tv/README.md) for the Android SDK requirements and [development](docs/development.md) for the plugin and web client.
