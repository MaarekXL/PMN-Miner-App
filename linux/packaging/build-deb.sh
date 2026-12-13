#!/bin/sh
set -eu
umask 022

packaging_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
repo_dir=$(CDPATH= cd -- "$packaging_dir/../.." && pwd)
project="$repo_dir/linux/PmnMinerApp.Linux.csproj"
output_dir=${1:-"$repo_dir/artifacts"}
version=${2:-}
if [ -z "$version" ]; then
    version=$(dotnet msbuild "$project" -nologo -getProperty:Version)
fi
debian_version=$(printf '%s' "$version" | sed 's/-/~/')-1
dpkg --validate-version "$debian_version"
mkdir -p "$output_dir"

stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
chmod 0755 "$stage"
app_dir="$stage/usr/lib/pmn-miner-app"
doc_dir="$stage/usr/share/doc/pmn-miner-app"

dotnet publish "$project" -c Release -r linux-x64 --self-contained true \
    "-p:Version=$version" -p:DebugType=none -o "$app_dir"

install -Dm755 "$packaging_dir/pmn-miner-app" "$stage/usr/bin/pmn-miner-app"
install -Dm644 "$packaging_dir/pmn-miner-app.desktop" "$stage/usr/share/applications/pmn-miner-app.desktop"
install -Dm644 "$repo_dir/src/Resources/PmnMark.png" "$stage/usr/share/icons/hicolor/256x256/apps/pmn-miner-app.png"
install -Dm644 "$packaging_dir/README.Debian" "$doc_dir/README.Debian"
install -Dm644 "$packaging_dir/copyright" "$doc_dir/copyright"
mv "$app_dir/licenses" "$doc_dir/licenses"
rm -r -- "$app_dir/miner" "$app_dir/miner-suprnova" "$app_dir/keryxd" "$app_dir/linux"
rm -- "$app_dir/README.md"
find "$app_dir" -type f -exec chmod 0644 {} +
chmod 0755 "$app_dir/PmnMinerApp" "$app_dir/createdump"
sed "s/@VERSION@/$debian_version/" "$packaging_dir/changelog" | gzip -n -9 > "$doc_dir/changelog.Debian.gz"

# Include the runtime's notices and licenses carried by the resolved NuGet packages.
python3 - "$repo_dir/linux/obj/project.assets.json" "$app_dir" "$doc_dir/licenses" <<'PY'
import json
from pathlib import Path
import shutil
import sys

assets, app, notices = map(Path, sys.argv[1:])
assets = json.loads(assets.read_text())
runtime = json.loads((app / "PmnMinerApp.runtimeconfig.json").read_text())
runtime_version = next(framework["version"] for framework in runtime["runtimeOptions"]["includedFrameworks"]
                       if framework["name"] == "Microsoft.NETCore.App")
package_roots = [Path(folder) for folder in assets["packageFolders"]]
runtime_path = next(root / "microsoft.netcore.app.runtime.linux-x64" / runtime_version for root in package_roots
                    if (root / "microsoft.netcore.app.runtime.linux-x64" / runtime_version).is_dir())
for name in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
    shutil.copyfile(runtime_path / name, notices / f"dotnet-{name}")

for key, package in assets["targets"]["net10.0/linux-x64"].items():
    if package["type"] != "package" or not package.keys() & {"runtime", "native", "runtimeTargets"}:
        continue
    package_path = assets["libraries"][key]["path"]
    extracted = next((root / package_path for root in package_roots if (root / package_path).is_dir()), None)
    if extracted is None:
        continue
    for file in extracted.iterdir():
        if file.is_file() and file.name.lower().startswith(("license", "licence", "third-party-notices")):
            shutil.copyfile(file, notices / f"{key.split('/')[0]}-{file.name}")
PY

mkdir "$stage/DEBIAN"
size=$(du -sk "$stage/usr" | cut -f 1)
sed -e "s/@VERSION@/$debian_version/" -e "s/@SIZE@/$size/" "$packaging_dir/control" > "$stage/DEBIAN/control"
(
    cd "$stage"
    find usr -type f -print0 | LC_ALL=C sort -z | xargs -0 md5sum > DEBIAN/md5sums
)
dpkg-deb --root-owner-group -Zxz --threads-max=2 --build "$stage" "$output_dir"
