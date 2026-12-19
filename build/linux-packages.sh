#!/usr/bin/env bash
# Builds this branch's assemblies and wraps them in the upstream 7.0.65 NuGet packages.
#
# Responsible for: compiling the patched assemblies for net11.0 and producing six .nupkg files
#                  (uno.winui, uno.winrt, uno.winui.runtime.x11, uno.winui.webview.x11,
#                  uno.winui.composition.skia, uno.winui.graphics2dsk) plus SHA256SUMS.
# Not responsible for: publishing the packages (a release is cut from the output directory).
# Update when: the patched assembly set or the upstream package version changes.
#
# Usage: build/linux-packages.sh [output-dir]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${UNO_PACKAGE_VERSION:-7.0.65}"
OUT="${1:-$ROOT/artifacts/linux-packages}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$OUT" "$WORK/pkg"

dotnet build "$ROOT/src/Uno.UI/Uno.UI.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/Uno.WinRT/Uno.WinRT.Generic.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/AddIns/Uno.UI.WebView.X11/Uno.UI.WebView.X11.csproj" -f net11.0 -c Release -v q --nologo
dotnet build "$ROOT/src/Uno.UI.Composition/Uno.UI.Composition.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/Uno.UI.Runtime.X11/Uno.UI.Runtime.X11.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/Uno.UI.Composition.Drawing/Uno.UI.Composition.Drawing.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/Uno.UI.Composition.Skia/Uno.UI.Composition.Skia.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/AddIns/Uno.WinUI.Graphics2DSK/Uno.WinUI.Graphics2DSK.Crossruntime.csproj" -f net11.0 -c Debug -v q --nologo
dotnet build "$ROOT/src/SourceGenerators/Uno.UI.SourceGenerators/Uno.UI.SourceGenerators.csproj" -f netstandard2.0 -c Debug -v q --nologo

python3 - "$ROOT" "$WORK" "$VERSION" <<'PY'
import os
import shutil
import sys
import urllib.request
import zipfile

root, work, version = sys.argv[1], sys.argv[2], sys.argv[3]

files = {
    "Uno.UI.dll": "src/Uno.UI/bin/Uno.UI/Debug/net11.0/Uno.UI.dll",
    "Uno.WinRT.dll": "src/Uno.WinRT/bin/Uno.WinRT.Generic/Debug/net11.0/Uno.WinRT.dll",
    "Uno.UI.WebView.X11.dll": "src/AddIns/Uno.UI.WebView.X11/bin/Uno.UI.WebView.X11/Release/net11.0/Uno.UI.WebView.X11.dll",
    "Uno.UI.Composition.dll": "src/Uno.UI.Composition/bin/Uno.UI.Composition/Debug/net11.0/Uno.UI.Composition.dll",
    "Uno.UI.Runtime.X11.dll": "src/Uno.UI.Runtime.X11/bin/Debug/net11.0/Uno.UI.Runtime.X11.dll",
    "Uno.UI.Composition.Drawing.dll": "src/Uno.UI.Composition.Drawing/bin/Uno.UI.Composition.Drawing/Debug/net11.0/Uno.UI.Composition.Drawing.dll",
    "Uno.UI.Composition.Skia.dll": "src/Uno.UI.Composition.Skia/bin/Uno.UI.Composition.Skia/Debug/net11.0/Uno.UI.Composition.Skia.dll",
    "Uno.WinUI.Graphics2DSK.dll": "src/AddIns/Uno.WinUI.Graphics2DSK/bin/Uno.WinUI.Graphics2DSK.Crossruntime/Debug/net11.0/Uno.WinUI.Graphics2DSK.dll",
    "Uno.UI.SourceGenerators.dll": "src/SourceGenerators/Uno.UI.SourceGenerators/bin/Debug/netstandard2.0/Uno.UI.SourceGenerators.dll",
}

packages = {
    "uno.winui": {
        "lib/net11.0/Uno.UI.dll": "Uno.UI.dll",
        "lib/net11.0/Uno.UI.Composition.dll": "Uno.UI.Composition.dll",
        "lib/net11.0/Uno.UI.Composition.Drawing.dll": "Uno.UI.Composition.Drawing.dll",
        "analyzers/dotnet/cs/Uno.UI.SourceGenerators.dll": "Uno.UI.SourceGenerators.dll",
    },
    "uno.winrt": {
        "lib/net11.0/Uno.WinRT.dll": "Uno.WinRT.dll",
        "uno-runtime/net11.0/generic/Uno.WinRT.dll": "Uno.WinRT.dll",
    },
    "uno.winui.runtime.x11": {
        "lib/net11.0/Uno.UI.Runtime.X11.dll": "Uno.UI.Runtime.X11.dll",
    },
    "uno.winui.webview.x11": {
        "lib/net11.0/Uno.UI.WebView.X11.dll": "Uno.UI.WebView.X11.dll",
    },
    "uno.winui.composition.skia": {
        "lib/net11.0/Uno.UI.Composition.Skia.dll": "Uno.UI.Composition.Skia.dll",
    },
    "uno.winui.graphics2dsk": {
        "lib/net11.0/Uno.WinUI.Graphics2DSK.dll": "Uno.WinUI.Graphics2DSK.dll",
    },
}

for name, rel in files.items():
    path = os.path.join(root, rel)
    if not os.path.isfile(path):
        sys.exit(f"missing build output: {path}")
    shutil.copy2(path, os.path.join(work, name))

for package_id, replacements in packages.items():
    url = f"https://api.nuget.org/v3-flatcontainer/{package_id}/{version}/{package_id}.{version}.nupkg"
    upstream = os.path.join(work, f"{package_id}.{version}.nupkg")
    if not os.path.isfile(upstream):
        print(f"downloading {url}")
        urllib.request.urlretrieve(url, upstream)
    target = os.path.join(work, "pkg", f"{package_id}.{version}.nupkg")
    with zipfile.ZipFile(upstream) as src, zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as dst:
        seen = set()
        for item in src.infolist():
            name = item.filename
            if name.endswith(".signature.p7s"):
                continue
            if name in replacements:
                seen.add(name)
                dst.write(os.path.join(work, replacements[name]), name)
            else:
                dst.writestr(item, src.read(name))
        missing = set(replacements) - seen
        if missing:
            sys.exit(f"{package_id}: upstream package has no entries: {sorted(missing)}")
print("packed:", ", ".join(sorted(packages)))
PY

install -m644 "$WORK"/pkg/*.nupkg "$OUT"/
( cd "$OUT" && sha256sum ./*.nupkg > SHA256SUMS )
echo "packages written to $OUT"
