#!/bin/bash
# Builds FfviCoop.dll against a game folder where BepInEx has run once.
# Usage: plugin/build.sh OUTPUT_DIR [--debug-hooks]
set -euo pipefail
T=${FFVI_TEST_DIR:?set it to your build folder, see README.md}; G=${FFVI_GAME_DIR:-$T/game}; DOTNET=${DOTNET:-$T/dotnet/dotnet}
here=$(cd "$(dirname "$0")" && pwd); out=$1; mkdir -p "$out"
export DOTNET_CLI_UI_LANGUAGE=en
refs=(); for f in "$G"/dotnet/*.dll "$G"/BepInEx/core/*.dll "$G"/BepInEx/interop/*.dll; do
  case ${f##*/} in clr*|coreclr*|host*|mscordac*|mscordbi*|dbgshim*|mscorrc*|msquic*|dobby*|Microsoft.DiaSymReader*|*.Native.dll|createdump*|ucrtbase*|api-ms*) ;; *) refs+=("-r:$f");; esac
done
def=(); [ "${2:-}" = --debug-hooks ] && def=(-define:DEBUG_HOOKS)
"$DOTNET" "$(dirname "$DOTNET")"/sdk/*/Roslyn/bincore/csc.dll -nologo -noconfig -nostdlib -target:library -optimize+ -unsafe -langversion:latest -preferreduilang:en \
  -nowarn:CS1701,CS1702 "${def[@]}" -out:"$out/FfviCoop.dll" "${refs[@]}" "$here"/*.cs
