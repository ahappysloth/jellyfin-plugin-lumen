#!/usr/bin/env bash
# Offline TV build with Android SDK tools and the same icon as the web app.
set -euo pipefail
cd "$(dirname "$0")"
SDK="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-$HOME/Library/Android/sdk}}"
TOOLS="$SDK/build-tools/36.0.0"
ANDROID="$SDK/platforms/android-36/android.jar"
OUT="$PWD/../artifacts/tv"
mkdir -p "$OUT"
BUILD="$(mktemp -d "$OUT/build.XXXXXXXX")"
trap 'rm -rf "$BUILD"' EXIT
mkdir -p "$BUILD"/{gen,classes,tests,res/drawable-nodpi}
javac -d "$BUILD/tests" src/Server.java src/Release.java test/ServerTest.java test/ReleaseTest.java
java -ea -cp "$BUILD/tests" io.turnal.lumen.tv.ServerTest
java -ea -cp "$BUILD/tests" io.turnal.lumen.tv.ReleaseTest

cp -R res/. "$BUILD/res/"
cp ../client/public/lumen-icon-192.png "$BUILD/res/drawable-nodpi/lumen.png"
"$TOOLS/aapt2" compile --dir "$BUILD/res" -o "$BUILD/res.zip"
"$TOOLS/aapt2" link -I "$ANDROID" --manifest AndroidManifest.xml --java "$BUILD/gen" \
    -o "$BUILD/unsigned.apk" "$BUILD/res.zip"
javac --release 8 -cp "$ANDROID" -d "$BUILD/classes" src/*.java "$BUILD/gen/io/turnal/lumen/tv/R.java"
"$TOOLS/d8" --min-api 26 --lib "$ANDROID" --output "$BUILD" "$BUILD"/classes/io/turnal/lumen/tv/*.class
(cd "$BUILD" && zip -q unsigned.apk classes.dex)
"$TOOLS/zipalign" -f 4 "$BUILD/unsigned.apk" "$BUILD/aligned.apk"

# Signing belongs to this Mac, independent of the checkout. Never silently replace a missing identity.
SIGNING="$HOME/.local/share/lumen-tv/signing"
if [[ "${1:-}" == --init-signing ]]; then
    (umask 077
     mkdir -p "$(dirname "$SIGNING")"
     mkdir "$SIGNING"
     openssl rand -hex 32 > "$SIGNING/passphrase"
     keytool -genkeypair -keystore "$SIGNING/release.p12" -storetype PKCS12 \
         -storepass:file "$SIGNING/passphrase" -alias lumen-tv -keyalg RSA -keysize 3072 \
         -validity 15000 -dname 'CN=Lumen TV')
elif [[ $# != 0 ]]; then
    echo "Usage: ./tv/build.sh [--init-signing]" >&2
    exit 1
fi
if [[ ! -f "$SIGNING/release.p12" || ! -f "$SIGNING/passphrase" ]]; then
    echo "Restore your Lumen TV signing directory. For a new identity only, run ./tv/build.sh --init-signing." >&2
    exit 1
fi
"$TOOLS/apksigner" sign --ks "$SIGNING/release.p12" --ks-pass "file:$SIGNING/passphrase" \
    --v4-signing-enabled false --out "$BUILD/Lumen-TV.apk" "$BUILD/aligned.apk"
"$TOOLS/apksigner" verify --verbose "$BUILD/Lumen-TV.apk"
mv "$BUILD/Lumen-TV.apk" "$OUT/Lumen-TV.apk"
rm -f "$OUT/Lumen-TV.apk.idsig"
echo "$OUT/Lumen-TV.apk"
