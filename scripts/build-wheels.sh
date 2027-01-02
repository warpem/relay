#!/usr/bin/env bash
# Build the three wheels a Relay installation consists of, all from this checkout:
#   warplib-cpu  from the Warp submodule     (GPL-3.0; WarpLib's managed assemblies)
#   elksharp     from the ElkSharp submodule (EPL-2.0)
#   relay-em     Relay, the relay command and Bakery (MIT), pinned to exactly those two
#
# Usage: scripts/build-wheels.sh OUT_DIR
#
# Relay is framework-dependent .NET without native launchers, so one relay-em wheel serves Linux on x86-64 and ARM64:
# only SkiaSharp's native libraries differ, and the wheel carries both.
#
# Versions come from `git describe` in each repository (v* tags); builds between tags get a local version such as
# 0.1.0.dev812+g1a2b3c4, which installs from a file but which PyPI refuses. Needs full git history in all three
# repositories, the .NET 10 SDK and uv. Stdout lists the three wheels.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 OUT_DIR" >&2
  exit 2
fi
platforms=(linux-x64 linux-arm64)

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
mkdir -p "$1"
out=$(cd "$1" && pwd)

relay_version() {
  if [[ $(git -C "$repo" rev-parse --is-shallow-repository) == true ]]; then
    echo "error: shallow clone; fetch full history or set RELAY_VERSION" >&2
    return 1
  fi
  local describe
  if describe=$(git -C "$repo" describe --tags --long --abbrev=7 --match 'v[0-9]*' 2>/dev/null); then
    [[ $describe =~ ^v(.+)-([0-9]+)-g([0-9a-f]+)$ ]] || { echo "error: can't parse '$describe'" >&2; return 1; }
    if [[ ${BASH_REMATCH[2]} == 0 ]]; then
      echo "${BASH_REMATCH[1]}"
    else
      echo "${BASH_REMATCH[1]}+${BASH_REMATCH[2]}.g${BASH_REMATCH[3]}"
    fi
  else
    echo "0.1.0.dev$(git -C "$repo" rev-list --count HEAD)+g$(git -C "$repo" rev-parse --short=7 HEAD)"
  fi
}

wheel_version() {
  uv run --no-project --quiet python -I -c '
import sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as wheel:
    metadata = next(n for n in wheel.namelist() if n.endswith(".dist-info/METADATA"))
    print(next(l.split(":", 1)[1].strip() for l in wheel.read(metadata).decode().splitlines() if l.startswith("Version:")))
' "$1"
}

warplib=$("$repo/Warp/scripts/build-warplib-wheel.sh" "$out")
elksharp=$("$repo/ElkSharp/scripts/build-wheel.sh" "$out")

export RELAY_VERSION=${RELAY_VERSION:-$(relay_version)}
export RELAY_WARPLIB_VERSION=$(wheel_version "$warplib")
export RELAY_ELKSHARP_VERSION=$(wheel_version "$elksharp")
export RELAY_WHEEL_PLATFORM=manylinux_2_28_x86_64.manylinux_2_28_aarch64
echo "relay-em $RELAY_VERSION with warplib-cpu $RELAY_WARPLIB_VERSION and elksharp $RELAY_ELKSHARP_VERSION" >&2

# The wheel bundles the published application inside the relay_em package. Remove it afterwards: a development
# install would otherwise run this build instead of RELAY_APP_DIR.
app="$repo/Manager/src/relay_em/app"
rm -rf "$app"
trap 'rm -rf "$app"' EXIT
dotnet publish "$repo/Relay/Relay.csproj" -c Release -o "$app" \
  -nologo -v:q -clp:ErrorsOnly -nodeReuse:false -p:DebugType=None -p:UseAppHost=false >&2
for runtime_dir in "$app"/runtimes/*; do
  [[ " ${platforms[*]} " == *" $(basename "$runtime_dir") "* ]] || rm -r "$runtime_dir"
done
uv run --no-project --quiet python -I "$repo/packaging/strip_split_assemblies.py" "$app" "$warplib" "$elksharp"

if [[ -z ${SOURCE_DATE_EPOCH:-} ]]; then
  SOURCE_DATE_EPOCH=$(git -C "$repo" log -1 --format=%ct)
  export SOURCE_DATE_EPOCH
fi
before=$(ls "$out")
uv build --wheel --quiet --out-dir "$out" "$repo" >&2
relay=$(comm -13 <(echo "$before") <(ls "$out") | grep '^relay_em-' || ls -t "$out"/relay_em-*.whl | head -1)
relay=$(cd "$out" && realpath "$(basename "$relay")")

printf '%s\n' "$warplib" "$elksharp" "$relay"
