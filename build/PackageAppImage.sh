#!/usr/bin/env bash
set -euo pipefail
missing=()
for command in cat chmod cp curl dirname file mkdir mktemp mv readlink realpath rm sha256sum uname; do
    command -v "$command" > /dev/null || missing+=("$command")
done
if (( ${#missing[@]} )); then
    printf 'Missing AppImage packaging commands: %s. On Ubuntu, install bash, coreutils, curl and file.\n' "${missing[*]}" >&2
    exit 1
fi
if [[ "${1:-}" == --check-prerequisites ]]; then target=${2:-}; else target=${4:-}; fi
case "$target" in
    linux-x64)
        arch=x86_64
        tool_hash=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
        runtime_hash=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
        ;;
    linux-arm64)
        arch=aarch64
        tool_hash=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
        runtime_hash=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
        ;;
    *) printf 'Unsupported AppImage target: %s. Use linux-x64 or linux-arm64.\n' "$target" >&2; exit 1 ;;
esac
host=$(uname -m)
if [[ $host != "$arch" ]]; then
    printf 'AppImage packaging for %s requires a native %s host, found %s.\n' "$target" "$arch" "$host" >&2
    exit 1
fi
if [[ $1 == --check-prerequisites ]]; then exit 0; fi

publish_dir=$(realpath "$1")
output_file=$(realpath -m "$2")
version=$3
case "$arch:$(LC_ALL=C file -b -- "$publish_dir/sip-testing-tool")" in
    x86_64:ELF\ 64-bit\ LSB*,\ x86-64,* | aarch64:ELF\ 64-bit\ LSB*,\ ARM\ aarch64,*) ;;
    *) printf 'The Linux apphost does not match %s.\n' "$target" >&2; exit 1 ;;
esac
repo_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
tool_dir="$repo_dir/artifacts/tools/appimage/$arch"
mkdir -p "$tool_dir" "$repo_dir/artifacts/avalonia"

temporary=
workspace=
cleanup() {
    if [[ -n "$temporary" ]]; then rm -f -- "$temporary"; fi
    if [[ -n "$workspace" ]]; then rm -rf -- "$workspace"; fi
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

checksum_matches() {
    local actual
    actual=$(sha256sum < "$1") && [[ "${actual%% *}" == "$2" ]]
}

# Pin both AppImage tools; the published application supplies the separate .NET runtime.
download_verified() {
    local url=$1 file=$2 expected=$3 executable=${4:-}
    if [[ -f "$file" && ! -L "$file" ]] && checksum_matches "$file" "$expected"; then
        return
    fi
    temporary=$(mktemp -- "$file.tmp.XXXXXXXX")
    if ! curl --fail --location --retry 3 --connect-timeout 15 --max-time 120 --output "$temporary" "$url"; then
        printf 'Could not download %s.\n' "${file##*/}" >&2
        return 1
    fi
    if ! checksum_matches "$temporary" "$expected"; then
        printf 'SHA-256 mismatch for %s.\n' "${file##*/}" >&2
        return 1
    fi
    if [[ $executable == executable ]]; then chmod +x "$temporary"; fi
    mv -fT -- "$temporary" "$file"
    temporary=
}
tool="$tool_dir/appimagetool-1.9.1-$arch.AppImage"
runtime="$tool_dir/runtime-20251108-$arch"
download_verified "https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-$arch.AppImage" "$tool" "$tool_hash" executable
download_verified "https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-$arch" "$runtime" "$runtime_hash"
chmod +x "$tool"

workspace=$(mktemp -d "$repo_dir/artifacts/avalonia/appimage-$arch.XXXXXXXX")
app_dir="$workspace/SipTestingTool.AppDir"
mkdir -p "$app_dir/usr/bin"
# Copy the complete self-contained publish output, retaining modes and relative links.
cp -a -- "$publish_dir/." "$app_dir/usr/bin/"
cp -- "$repo_dir/src/sip-testing-tool/Assets/app.png" "$app_dir/sip-testing-tool.png"
cat > "$app_dir/AppRun" <<'APPRUN'
#!/bin/sh
app_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
exec "$app_dir/usr/bin/sip-testing-tool" "$@"
APPRUN
chmod +x "$app_dir/AppRun" "$app_dir/usr/bin/sip-testing-tool"
cat > "$app_dir/sip-testing-tool.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=SIP Testing Tool
Exec=sip-testing-tool
Icon=sip-testing-tool
Categories=Utility;Development;
Terminal=false
X-AppImage-Version=$version
DESKTOP
# Extraction mode works without FUSE on build runners; the resulting runtime also supports it.
ARCH="$arch" VERSION="$version" APPIMAGE_EXTRACT_AND_RUN=1 "$tool" --runtime-file "$runtime" --no-appstream "$app_dir" "$output_file"
chmod +x "$output_file"
