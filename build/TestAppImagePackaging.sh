#!/usr/bin/env bash
set -euo pipefail

repo_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
trap 'printf "AppImage packaging test failed on line %s\n" "$LINENO" >&2' ERR
export FIXTURE="$fixture"
mkdir -p "$fixture"/{bin,build,publish,artifacts/avalonia,src/sip-testing-tool/Assets}
printf '%s\n' 'fixture' > "$fixture/publish/sip-testing-tool"
printf '%s\n' 'fixture' > "$fixture/src/sip-testing-tool/Assets/app.png"
printf '%s\n' 'runtime fixture' > "$fixture/runtime"
cat > "$fixture/tool" <<'TOOL'
#!/bin/bash
set -euo pipefail
cmp "$FIXTURE/runtime" "$2"
printf '%s\n' 'packaged' > "$5"
printf '%s\n' 'executed' >> "$FIXTURE/executions"
TOOL
tool_hash=$(sha256sum < "$fixture/tool")
runtime_hash=$(sha256sum < "$fixture/runtime")
sed -E "/^download_verified .*appimagetool/s/'[a-f0-9]{64}'/'${tool_hash%% *}'/; /^download_verified .*type2-runtime/s/'[a-f0-9]{64}'/'${runtime_hash%% *}'/" \
    "$repo_dir/build/PackageAppImage.sh" > "$fixture/build/PackageAppImage.sh"

cat > "$fixture/bin/curl" <<'CURL'
#!/bin/bash
set -euo pipefail
url=${!#}
while [[ $1 != --output ]]; do shift; done
output=$2
printf '%s\n' "$url" >> "$FIXTURE/downloads"
if [[ $url == */appimagetool-x86_64.AppImage ]]; then
    case ${DOWNLOAD_MODE:-valid} in
        failed) printf 'partial' > "$output"; exit 18 ;;
        wrong-checksum) printf 'incorrect' > "$output"; exit 0 ;;
        interrupted) printf 'partial' > "$output"; kill -TERM "$PPID"; exit 18 ;;
        concurrent)
            printf 'partial' > "$output"
            : > "$FIXTURE/ready-${SLOT:?}"
            for ((attempt = 0; attempt < 500; attempt++)); do
                if [[ -f "$FIXTURE/resume" ]]; then break; fi
                sleep .02
            done
            [[ -f "$FIXTURE/resume" ]]
            ;;
    esac
    cp -- "$FIXTURE/tool" "$output"
else
    cp -- "$FIXTURE/runtime" "$output"
fi
CURL
chmod +x "$fixture/bin/curl"
export PATH="$fixture/bin:$PATH"
script="$fixture/build/PackageAppImage.sh"
cache="$fixture/artifacts/tools/appimage"
tool="$cache/appimagetool-1.9.1-x86_64.AppImage"
runtime="$cache/runtime-20251108-x86_64"

package() {
    bash "$script" "$fixture/publish" "$fixture/${1:-test}.AppImage" '0.0.0-dev'
}

# Remove commands from PATH one at a time, leaving downloads mocked.
mkdir "$fixture/limited"
for name in cat chmod cp curl dirname file mkdir mktemp mv readlink realpath rm sha256sum; do
    ln -s "$(command -v "$name")" "$fixture/limited/$name"
done
for name in file realpath; do
    mv "$fixture/limited/$name" "$fixture/disabled"
    if PATH="$fixture/limited" "$BASH" "$script" "$fixture/publish" "$fixture/test.AppImage" '0.0.0-dev' 2>"$fixture/error"; then
        exit 1
    fi
    grep -F "Missing AppImage packaging commands: $name." "$fixture/error"
    [[ ! -e "$cache" && ! -e "$fixture/downloads" ]]
    mv "$fixture/disabled" "$fixture/limited/$name"
done
PATH="$fixture/limited" "$BASH" "$script" --check-prerequisites
[[ ! -e "$cache" && ! -e "$fixture/downloads" ]]

for mode in failed wrong-checksum interrupted; do
    status=0
    DOWNLOAD_MODE=$mode package 2>"$fixture/error" || status=$?
    case "$mode" in
        failed) [[ $status -ne 0 ]]; grep -F 'Could not download appimagetool' "$fixture/error" ;;
        wrong-checksum) [[ $status -ne 0 ]]; grep -F 'SHA-256 mismatch for appimagetool' "$fixture/error" ;;
        interrupted) [[ $status -eq 143 ]] ;;
    esac
    [[ ! -e "$tool" && ! -e "$runtime" && ! -e "$fixture/executions" && ! -e "$fixture/test.AppImage" ]]
    [[ -z $(find "$cache" -mindepth 1 -print) ]]
done

package
[[ -x "$tool" && -x "$fixture/test.AppImage" ]]
cmp "$fixture/tool" "$tool"
cmp "$fixture/runtime" "$runtime"
[[ $(wc -l < "$fixture/downloads") -eq 5 ]]
package
[[ $(wc -l < "$fixture/downloads") -eq 5 ]]
printf 'corrupt' > "$tool"
printf 'corrupt' > "$runtime"
package
[[ $(wc -l < "$fixture/downloads") -eq 7 && $(wc -l < "$fixture/executions") -eq 3 ]]
cmp "$fixture/tool" "$tool"
cmp "$fixture/runtime" "$runtime"

rm -f -- "$tool"
DOWNLOAD_MODE=concurrent SLOT=first package first &
first=$!
DOWNLOAD_MODE=concurrent SLOT=second package second &
second=$!
for ((attempt = 0; attempt < 500; attempt++)); do
    if [[ -f "$fixture/ready-first" && -f "$fixture/ready-second" ]]; then break; fi
    sleep .02
done
[[ -f "$fixture/ready-first" && -f "$fixture/ready-second" && ! -e "$tool" ]]
temporary_files=("$tool".tmp.*)
[[ ${#temporary_files[@]} -eq 2 ]]
: > "$fixture/resume"
wait "$first"
wait "$second"
cmp "$fixture/tool" "$tool"
[[ -x "$fixture/first.AppImage" && -x "$fixture/second.AppImage" ]]
[[ -z $(find "$cache" -name '*.tmp.*' -print) ]]
echo 'Verified AppImage prerequisites and atomic tool cache recovery.'
