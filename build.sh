#!/usr/bin/env bash
# Baut, testet und packt Treiber-Wächter. Braucht das .NET 10 SDK, zip und NSIS (makensis), gedacht für Linux.
set -euo pipefail
cd "$(dirname "$0")"
VERSION=$(grep -oP '(?<=<Version>)[^<]+' Directory.Build.props)
OUT=artifacts/TreiberWaechter-$VERSION
SETUP=artifacts/TreiberWaechter-Setup.exe
rm -rf "$OUT" "artifacts/TreiberWaechter-$VERSION.zip" "$SETUP"
[ -n "${OHNE_TESTS:-}" ] || dotnet test tests/TreiberWaechter.Core.Tests -c Release
for p in TreiberWaechter.Dienst TreiberWaechter.App; do
  dotnet publish "src/$p" -c Release -r win-x64 --self-contained -p:DebugType=none -o "$OUT/Programm"
done
cp -r installer/* "$OUT/"
# Lizenztexte gehören in den Programmordner. Die .NET-Texte kommen aus genau der Laufzeit, die mitgeliefert wird.
NET=$(grep -oP '(?<="runtimepack\.Microsoft\.NETCore\.App\.Runtime\.win-x64/)[^"]+' "$OUT/Programm/TreiberWaechter.Dienst.deps.json" | head -1)
PAKETE=$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //')
cp -r lizenzen "$OUT/Programm/"
cp "$PAKETE/microsoft.netcore.app.runtime.win-x64/$NET/LICENSE.TXT" "$OUT/Programm/lizenzen/NET-MIT.txt"
cp "$PAKETE/microsoft.netcore.app.runtime.win-x64/$NET/THIRD-PARTY-NOTICES.TXT" "$OUT/Programm/lizenzen/NET-Drittanbieter.txt"
{ cat setup/hinweis.txt; printf '\r\n----------------------------------------\r\n\r\n'; sed 's/\r*$/\r/' lizenzen/Microsoft-NET-Library.txt; } > artifacts/bedingungen.txt
# Deinstallieren.exe liegt im Programmordner, damit auch die Selbstaktualisierung sie mitbringt.
mkdir -p "$OUT/Programm/setup"
nsis() { makensis -DBEDINGUNGEN="$PWD/artifacts/bedingungen.txt" -DSEITE="$PWD/setup/seite.bmp" -V2 -INPUTCHARSET UTF8 -DVERSION="$VERSION" -DPAKET="$PWD/$OUT" -DICON="$PWD/src/TreiberWaechter.App/TreiberWaechter.ico" "$@" setup/TreiberWaechter.nsi; }
nsis -DZIEL="$PWD/artifacts/zwischen.exe" -DNUR_DEINSTALLIEREN="$PWD/$OUT/Programm/setup/Deinstallieren.exe"
rm artifacts/zwischen.exe
nsis -DZIEL="$PWD/$SETUP"
(cd artifacts && zip -qr "TreiberWaechter-$VERSION.zip" "TreiberWaechter-$VERSION")
echo "Paket: artifacts/TreiberWaechter-$VERSION.zip und $SETUP"
