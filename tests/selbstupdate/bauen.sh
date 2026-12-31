#!/usr/bin/env bash
# Baut drei Testversionen in einer Kopie des Quellcodes: alt, neu und eine, deren Dienst nicht startet.
# Schlüssel und Adressen werden nur in dieser Kopie ersetzt; im echten Programm sind sie fest eingebaut.
set -euo pipefail
cd "$(dirname "$0")/../.."
REPO=$PWD
OUT=$REPO/artifacts/e2e
WORK=$(mktemp -d)
rm -rf "$OUT"; mkdir -p "$OUT"
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$WORK/privat.pem" 2>/dev/null
openssl pkey -in "$WORK/privat.pem" -pubout -out "$WORK/pub.pem"
TW_SIGNING_KEY=$(cat "$WORK/privat.pem"); export TW_SIGNING_KEY

baue() { # Version, kaputt?
  local version=$1 dir=$WORK/$1
  mkdir "$dir"
  git ls-files -z --cached --others --exclude-standard | xargs -0 cp --parents -t "$dir"
  python3 - "$dir" "$version" "$WORK/pub.pem" "${2:-}" <<'PY'
import re, sys
d, version, pub, broken = sys.argv[1:]
def sub(path, pattern, repl):
    s = open(f"{d}/{path}", encoding="utf-8").read()
    s, n = re.subn(pattern, lambda m: repl, s, flags=re.S)
    assert n == 1, (path, pattern, n)
    open(f"{d}/{path}", "w", encoding="utf-8").write(s)
core = "src/TreiberWaechter.Core/ProgramRelease.cs"
pem = "".join("        " + l + "\n" for l in open(pub).read().strip().splitlines())
sub(core, r'PublicKeyPem = """.*?"""', 'PublicKeyPem = """\n' + pem + '        """')
sub(core, r'ManifestUrl = "[^"]*"', 'ManifestUrl = "http://127.0.0.1:8765/programm.json"')
sub(core, r'DownloadPrefix = "[^"]*"', 'DownloadPrefix = "http://127.0.0.1:8765/"')
sub("Directory.Build.props", r"<Version>[^<]*</Version>", f"<Version>{version}</Version>")
if broken:
    sub("src/TreiberWaechter.Dienst/Program.cs", r"var builder = Host", 'if (args.Length == 0) throw new InvalidOperationException("Absichtlich kaputt");\nvar builder = Host')
PY
  (cd "$dir" && OHNE_TESTS=1 ./build.sh >"$dir.log" 2>&1) || { tail -40 "$dir.log"; exit 1; }
  mkdir -p "$OUT/v$version"
  cp "$dir/artifacts/TreiberWaechter-$version.zip" "$dir/artifacts/TreiberWaechter-Setup.exe" "$OUT/v$version/"
  (cd "$dir" && dotnet run --project veroeffentlichung/TreiberWaechter.Veroeffentlichen -c Release -- "$OUT/v$version/TreiberWaechter-$version.zip" "$version" "$OUT/v$version/programm.json")
}
# Gleichzeitig, jede Version in ihrem eigenen Ordner.
baue 0.0.1 & a=$!
baue 0.0.2 & b=$!
baue 0.0.3 kaputt & c=$!
wait $a; wait $b; wait $c
rm -rf "$WORK"
