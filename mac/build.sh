#!/bin/sh
# Compila la app. Uso: ./build.sh [Debug|Release]
set -e
cd "$(dirname "$0")"
xcodegen generate --quiet
xcodebuild -project Mailto.xcodeproj -scheme Mailto -configuration "${1:-Debug}" -derivedDataPath build build -quiet
echo "Lista en $(pwd)/build/Build/Products/${1:-Debug}/Mailto.app"
