#!/bin/bash
# Builds dist/ffvi-coop: the launcher, the mod's files and the README.
# FFVI_TEST_DIR holds the unpacked BepInEx, the .NET SDK and a game copy that has been run with BepInEx once.
set -euo pipefail
T=${FFVI_TEST_DIR:?set it to your build folder, see README.md}; cd "$(dirname "$0")"; out=dist/ffvi-coop
rm -rf dist; mkdir -p $out/mod/BepInEx/{plugins,config}
cargo build --release --quiet
plugin/build.sh "$PWD/dist/plugin"
cp target/release/ffvi-coop README.md $out/; cp -r docs licenses $out/
cp -r "$T"/bepinex-unpacked/{winhttp.dll,doorstop_config.ini,.doorstop_version,dotnet} $out/mod/
cp -r "$T"/bepinex-unpacked/BepInEx/core $out/mod/BepInEx/
cp dist/plugin/FfviCoop.dll $out/mod/BepInEx/plugins/
printf '[Logging.Console]\nEnabled = false\n' > $out/mod/BepInEx/config/BepInEx.cfg
rm -r dist/plugin
tar czf dist/ffvi-coop-linux-x64.tar.gz -C dist ffvi-coop
du -sh dist/*
