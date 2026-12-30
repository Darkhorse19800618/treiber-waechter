#!/usr/bin/env bash
# Baut, testet und packt Treiber-Wächter (läuft unter Linux und Windows mit .NET 10 SDK).
set -euo pipefail
cd "$(dirname "$0")"
VERSION=$(grep -oP '(?<=<Version>)[^<]+' Directory.Build.props)
OUT=artifacts/TreiberWaechter-$VERSION
rm -rf "$OUT" "artifacts/TreiberWaechter-$VERSION.zip"
[ -n "${OHNE_TESTS:-}" ] || dotnet test tests/TreiberWaechter.Core.Tests -c Release
for p in TreiberWaechter.Dienst TreiberWaechter.App; do
  dotnet publish "src/$p" -c Release -r win-x64 --self-contained -p:DebugType=none -o "$OUT/Programm"
done
cp -r installer/* "$OUT/"
(cd artifacts && zip -qr "TreiberWaechter-$VERSION.zip" "TreiberWaechter-$VERSION")
echo "Paket: artifacts/TreiberWaechter-$VERSION.zip"
