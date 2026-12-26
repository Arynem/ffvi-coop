#!/bin/bash
# Builds the interop inspector. Then: tools/dump/run.sh list|type REGEX
set -euo pipefail
T=${FFVI_TEST_DIR:?set it to your build folder, see README.md}; here=$(cd "$(dirname "$0")" && pwd); out=$T/build/dump
export DOTNET_CLI_UI_LANGUAGE=en DOTNET_CLI_TELEMETRY_OPTOUT=1
mkdir -p "$out"
refs=(); for f in "$T"/dotnet/packs/Microsoft.NETCore.App.Ref/*/ref/net8.0/*.dll; do refs+=("-r:$f"); done
"$T/dotnet/dotnet" "$T"/dotnet/sdk/*/Roslyn/bincore/csc.dll -nologo -out:"$out/dump.dll" "${refs[@]}" -r:"$T/game/BepInEx/core/Mono.Cecil.dll" "$here/Dump.cs"
cp "$T"/game/BepInEx/core/Mono.Cecil*.dll "$out/"
echo '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}' > "$out/dump.runtimeconfig.json"
