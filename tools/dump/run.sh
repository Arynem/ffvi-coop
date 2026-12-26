#!/bin/bash
T=${FFVI_TEST_DIR:?set it to your build folder, see README.md}
exec "$T/dotnet/dotnet" "$T/build/dump/dump.dll" "$T/game/BepInEx/interop/${DLL:-Assembly-CSharp.dll}" "$@"
