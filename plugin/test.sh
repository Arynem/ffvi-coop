#!/bin/bash
# Tests the window layout rules without the game.
set -euo pipefail
T=${FFVI_TEST_DIR:?set it to your build folder, see README.md}; here=$(cd "$(dirname "$0")" && pwd); out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
export DOTNET_CLI_UI_LANGUAGE=en
cat > "$out/t.cs" <<'C'
using System; using System.Collections.Generic; using System.Linq; using FfviCoop;
int bad = 0;
void Eq(string name, IEnumerable<Box> got, params Box[] want) {
    bool ok = got.SequenceEqual(want); if (!ok) bad++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}{(ok ? "" : ": " + string.Join(" ", got))}");
}
var a = new Box(0, 0, 1921, 1080); var b = new Box(-2560, 0, 2560, 1440); var c = new Box(1921, 0, 1920, 1080);
Eq("side by side, odd width", Layout.Arrange(new[] { 0, 0 }, new[] { a }, false), new(0, 0, 960, 1080), new(960, 0, 961, 1080));
Eq("stacked", Layout.Arrange(new[] { 0, 0 }, new[] { a }, true), new(0, 0, 1921, 540), new(0, 540, 1921, 540));
Eq("one each", Layout.Arrange(new[] { 0, 0 }, new[] { a, b, c }, false), a, b);
Eq("third shares the first", Layout.Arrange(new[] { 0, 0, 0 }, new[] { b, a }, false), new(-2560, 0, 1280, 1440), a, new(-1280, 0, 1280, 1440));
Eq("three on one", Layout.Arrange(new[] { 1, 1, 1 }, new[] { b, a }, false).Skip(1), new(-1280, 0, 1280, 720), new Box(-2560, 720, 2560, 720));
Eq("grid of four", Layout.Arrange(new[] { 1, 1, 1, 1 }, new[] { b }, false).Skip(3), new Box(-1280, 720, 1280, 720));
Eq("chosen monitors", Layout.Arrange(new[] { 3, 0 }, new[] { a, b, c }, false), c, a);
Eq("automatic avoids a chosen one", Layout.Arrange(new[] { 0, 1 }, new[] { a, b }, false), b, a);
Eq("monitor unplugged", Layout.Arrange(new[] { 1, 3 }, new[] { a, b }, false), a, b);
Eq("no monitors", Layout.Arrange(new[] { 0 }, new Box[0], false));
return bad;
C
refs=(); for f in "$T"/dotnet/packs/Microsoft.NETCore.App.Ref/*/ref/net8.0/*.dll; do refs+=("-r:$f"); done
"$T/dotnet/dotnet" "$T"/dotnet/sdk/*/Roslyn/bincore/csc.dll -nologo -langversion:latest -out:"$out/t.dll" "${refs[@]}" "$out/t.cs" "$here/Layout.cs"
echo '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}' > "$out/t.runtimeconfig.json"
"$T/dotnet/dotnet" "$out/t.dll"
