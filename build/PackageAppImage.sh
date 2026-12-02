#!/usr/bin/env bash
set -euo pipefail
missing=()
for command in cat chmod cp curl dirname file mkdir mktemp mv readlink realpath rm sha256sum; do
    command -v "$command" > /dev/null || missing+=("$command")
done
if (( ${#missing[@]} )); then
    printf 'Missing AppImage packaging commands: %s. On Ubuntu, install bash, coreutils, curl and file.\n' "${missing[*]}" >&2
    exit 1
fi
if [[ "${1:-}" == --check-prerequisites ]]; then
    exit 0
fi

publish_dir=$(realpath "$1")
output_file=$(realpath -m "$2")
version=$3
repo_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
tool_dir="$repo_dir/artifacts/tools/appimage"
mkdir -p "$tool_dir"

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
tool="$tool_dir/appimagetool-1.9.1-x86_64.AppImage"
runtime="$tool_dir/runtime-20251108-x86_64"
download_verified 'https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-x86_64.AppImage' "$tool" 'ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0' executable
download_verified 'https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64' "$runtime" '2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d'
chmod +x "$tool"

workspace=$(mktemp -d "$repo_dir/artifacts/avalonia/appimage.XXXXXXXX")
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
ARCH=x86_64 VERSION="$version" APPIMAGE_EXTRACT_AND_RUN=1 "$tool" --runtime-file "$runtime" --no-appstream "$app_dir" "$output_file"
chmod +x "$output_file"
