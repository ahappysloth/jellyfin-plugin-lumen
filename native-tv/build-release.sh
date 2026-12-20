#!/usr/bin/env bash
# Signed Lumen Native release, signed offline with the existing Lumen TV identity. See UPDATES.md.
# Never creates, replaces or prints signing keys. --dry-run builds and checks the unsigned APK only.
set -euo pipefail
cd "$(dirname "$0")"
SDK="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-$HOME/Library/Android/sdk}}"
export ANDROID_HOME="$SDK"
TOOLS="$SDK/build-tools/36.0.0"
PACKAGE=io.turnal.lumen.tv.nativeapp
NAME=Lumen-TV-Native.apk
LIMIT=$((16 * 1024 * 1024)) # Release.LIMIT: larger APKs are rejected by the updater.
# Shared with ./tv/build.sh. Restore it from your backup; never generate a new one for an update.
SIGNING="$HOME/.local/share/lumen-tv/signing"
OUT="$PWD/../artifacts/native-tv"

DRY=false
if [[ "${1:-}" == --dry-run && $# == 1 ]]; then DRY=true
elif [[ $# != 0 ]]; then
    echo "Usage: ./native-tv/build-release.sh [--dry-run]" >&2
    exit 1
fi
if ! $DRY && [[ ! -f "$SIGNING/release.p12" || ! -f "$SIGNING/passphrase" ]]; then
    echo "Restore the Lumen TV signing directory to $SIGNING first. See native-tv/UPDATES.md." >&2
    exit 1
fi

./gradlew --quiet testDebugUnitTest assembleRelease
UNSIGNED=build/outputs/apk/release/lumen-native-tv-release-unsigned.apk
BADGING="$("$TOOLS/aapt2" dump badging "$UNSIGNED")"
CODE="$(sed -nE "1s/^package: name='([^']+)' versionCode='([0-9]+)'.*/\2/p" <<<"$BADGING")"
if [[ "$(sed -nE "1s/^package: name='([^']+)'.*/\1/p" <<<"$BADGING")" != "$PACKAGE" || -z "$CODE" ]]; then
    echo "Unexpected package in $UNSIGNED" >&2
    exit 1
fi
if grep -q '^application-debuggable' <<<"$BADGING"; then
    echo "Refusing to sign a debuggable build" >&2
    exit 1
fi

mkdir -p "$OUT"
BUILD="$(mktemp -d "$OUT/build.XXXXXXXX")"
trap 'rm -rf "$BUILD"' EXIT
"$TOOLS/zipalign" -f -p 4 "$UNSIGNED" "$BUILD/aligned.apk"
fits() {
    local bytes; bytes="$(wc -c < "$1" | tr -d '[:space:]')"
    if (( bytes > LIMIT )); then
        echo "$1 is $bytes bytes, over the updater's $LIMIT byte limit" >&2
        exit 1
    fi
}
fits "$BUILD/aligned.apk"
if $DRY; then
    echo "Dry run: build $CODE of $PACKAGE is ready to sign. Nothing was signed."
    exit 0
fi
"$TOOLS/apksigner" sign --ks "$SIGNING/release.p12" --ks-pass "file:$SIGNING/passphrase" \
    --v4-signing-enabled false --out "$BUILD/$NAME" "$BUILD/aligned.apk"
"$TOOLS/apksigner" verify --print-certs "$BUILD/$NAME"
fits "$BUILD/$NAME"
BYTES="$(wc -c < "$BUILD/$NAME" | tr -d '[:space:]')"
mv "$BUILD/$NAME" "$OUT/$NAME"
rm -f "$OUT/$NAME.idsig"
echo "$OUT/$NAME"
echo "Tag: tv-native-$CODE  Asset: $NAME  Bytes: $BYTES  sha256:$(shasum -a 256 "$OUT/$NAME" | cut -d' ' -f1)"
