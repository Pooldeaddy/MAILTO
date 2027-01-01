#!/bin/sh
# Genera mac/build/distribucion/Mailto-<versión>.dmg, firmado con Developer ID.
#   ./distribuir.sh                    compila, firma, notariza y grapa
#   ./distribuir.sh --sin-notarizar    se queda en el DMG firmado (otros Mac lo bloquearán)
# La notarización usa un perfil guardado en el llavero, «mailto-notary» o el que diga MAILTO_NOTARY_PROFILE (docs/DISTRIBUIR.md).
set -eu
cd "$(dirname "$0")"
PERFIL="${MAILTO_NOTARY_PROFILE:-mailto-notary}"
FIRMA="Developer ID Application"
EQUIPO=39A739K44P
# Otra carpeta de salida, para no borrar una app que se está usando desde la habitual.
OUT="${MAILTO_SALIDA:-$PWD/build/distribucion}"
NOTARIZAR=1; [ "${1:-}" = "--sin-notarizar" ] && NOTARIZAR=0

paso() { printf '\n== %s\n' "$1"; }
fallo() { echo "ERROR: $1" >&2; exit 1; }

# Se comprueba antes de compilar, para no esperar en balde.
[ $NOTARIZAR = 0 ] || xcrun notarytool history --keychain-profile "$PERFIL" >/dev/null 2>&1 || fallo "no hay un perfil de notarización válido llamado «$PERFIL». Mira docs/DISTRIBUIR.md"

notariza() {
    R="$OUT/notarizacion-$(basename "$1").json"
    xcrun notarytool submit "$1" --keychain-profile "$PERFIL" --wait --timeout 60m --output-format json > "$R" || { cat "$R"; fallo "no se pudo enviar a Apple"; }
    ID=$(plutil -extract id raw "$R"); ESTADO=$(plutil -extract status raw "$R")
    echo "$ESTADO ($ID)"
    [ "$ESTADO" = Accepted ] || { xcrun notarytool log "$ID" --keychain-profile "$PERFIL"; fallo "Apple no aceptó $(basename "$1")"; }
}

paso "Compilar para Apple Silicon e Intel"
rm -rf "$OUT"; mkdir -p "$OUT"
xcodegen generate --quiet
# Sin CODE_SIGN_INJECT_BASE_ENTITLEMENTS=NO, Xcode añade el permiso de depuración y Apple rechaza la app.
xcodebuild archive -project Mailto.xcodeproj -scheme Mailto -configuration Release -destination 'generic/platform=macOS' \
    -derivedDataPath build/distribucion-datos -archivePath "$OUT/Mailto.xcarchive" -quiet \
    ARCHS="arm64 x86_64" ONLY_ACTIVE_ARCH=NO CODE_SIGN_STYLE=Manual DEVELOPMENT_TEAM="$EQUIPO" CODE_SIGN_IDENTITY="$FIRMA" CODE_SIGN_INJECT_BASE_ENTITLEMENTS=NO OTHER_CODE_SIGN_FLAGS="--timestamp"
APP="$OUT/Mailto.app"
ditto "$OUT/Mailto.xcarchive/Products/Applications/Mailto.app" "$APP"

paso "Comprobar la firma"
codesign --verify --deep --strict "$APP"
codesign -dvv "$APP" 2>&1 | grep -q "Authority=Developer ID Application" || fallo "no está firmada con Developer ID"
codesign -dv "$APP" 2>&1 | grep -q "flags=.*runtime" || fallo "falta el entorno reforzado (hardened runtime)"
codesign -dvv "$APP" 2>&1 | grep -q "^Timestamp=" || fallo "falta el sello de tiempo"
! codesign -d --entitlements - --xml "$APP" 2>/dev/null | grep -q get-task-allow || fallo "lleva el permiso de depuración"
[ "$(lipo -archs "$APP/Contents/MacOS/Mailto" | tr ' ' '\n' | sort | xargs)" = "arm64 x86_64" ] || fallo "no es universal"
V=$(plutil -extract CFBundleShortVersionString raw "$APP/Contents/Info.plist")
echo "Mailto $V, correcta"

if [ $NOTARIZAR = 1 ]; then
    # La app lleva su propio sello para que se abra sin conexión después de copiarla.
    paso "Notarizar la app"
    ditto -c -k --keepParent "$APP" "$OUT/Mailto.zip"
    notariza "$OUT/Mailto.zip"
    xcrun stapler staple -q "$APP"; rm "$OUT/Mailto.zip"
fi

paso "Crear el DMG"
VENV=build/dmgbuild; [ -x $VENV/bin/dmgbuild ] || { python3 -m venv $VENV; $VENV/bin/pip install --quiet --disable-pip-version-check dmgbuild==1.6.5; }
swift distribucion/fondo.swift "$OUT/fondo.tiff"
DMG="$OUT/Mailto-$V.dmg"
$VENV/bin/dmgbuild -s distribucion/dmg.py -D app="$APP" -D fondo="$OUT/fondo.tiff" "Mailto" "$DMG" >/dev/null
codesign --sign "$FIRMA" --timestamp "$DMG"
codesign --verify --strict "$DMG"

if [ $NOTARIZAR = 1 ]; then
    paso "Notarizar el DMG"
    notariza "$DMG"
    xcrun stapler staple -q "$DMG"
    paso "Comprobar como otro Mac"
    xcrun stapler validate "$DMG"
    # Se mira el origen, no el veredicto: con Gatekeeper desactivado, spctl lo acepta todo.
    xcrun stapler validate "$APP"
    spctl --assess --type open --context context:primary-signature --verbose=2 "$DMG" 2>&1 | grep "source=Notarized Developer ID" || fallo "el DMG no consta como notarizado"
    spctl --assess --type execute --verbose=2 "$APP" 2>&1 | grep "source=Notarized Developer ID" || fallo "la app no consta como notarizada"
fi
rm "$OUT/fondo.tiff"
printf '\nListo: %s\n' "$DMG"; shasum -a 256 "$DMG" | cut -d' ' -f1
