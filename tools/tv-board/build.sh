#!/bin/bash
# Builds board.apk. Needs: aapt, dalvik-exchange (dx), zipalign, apksigner, JDK 8+, android.jar (API 34) in $ANDROID_JAR,
# and the signing key in $KEYSTORE with its password in $KEYSTORE_PASS (alias board). The key is not in this repository:
# the TV only takes an update signed with the same one.
set -e
cd "$(dirname "$0")"
: "${ANDROID_JAR:?}" "${KEYSTORE:?}" "${KEYSTORE_PASS:?}"
OUT=${OUT:-dist}
rm -rf "$OUT" && mkdir -p "$OUT/gen" "$OUT/classes"
aapt package -f -m -J "$OUT/gen" -M AndroidManifest.xml -S res -I "$ANDROID_JAR"
javac -nowarn -g -source 8 -target 8 -bootclasspath "$ANDROID_JAR" -d "$OUT/classes" $(find src "$OUT/gen" -name '*.java')
dalvik-exchange --dex --min-sdk-version=25 --output="$OUT/classes.dex" "$OUT/classes"
aapt package -f -M AndroidManifest.xml -S res -I "$ANDROID_JAR" -F "$OUT/raw.apk"
(cd "$OUT" && aapt add raw.apk classes.dex >/dev/null)
zipalign -f 4 "$OUT/raw.apk" "$OUT/aligned.apk"
apksigner sign --ks "$KEYSTORE" --ks-key-alias board --ks-pass env:KEYSTORE_PASS --min-sdk-version 25 --out "$OUT/board.apk" "$OUT/aligned.apk"
echo "built $OUT/board.apk"
