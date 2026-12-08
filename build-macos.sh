#!/bin/bash
set -e

usage() {
    printf '%s\n' 'Usage: ./build-macos.sh [desktop|console|mock-server|all|--help]' \
        'With no argument, build all three applications.'
}

fail() {
    printf 'Error: %s\n' "$*" >&2
    exit 1
}

validate_output_path() {
    local directory
    for directory in "$PWD/artifacts" "$artifacts" "$output_root" "$@"; do
        [[ ! -L $directory && ( ! -e $directory || -d $directory ) ]] ||
            fail "Use a real directory for '$directory'."
    done
}

if (( $# > 1 )); then
    usage >&2
    fail 'Choose a single application, all, or --help.'
fi
case "${1-all}" in
    desktop) apps=(sip-testing-tool) ;;
    console) apps=(sip-console) ;;
    mock-server) apps=(sip-mock-server) ;;
    all) apps=(sip-testing-tool sip-console sip-mock-server) ;;
    --help) usage; exit 0 ;;
    *) usage >&2; fail "Unknown application '$1'." ;;
esac

[[ $(uname -s) == Darwin ]] || fail 'Run this source build on macOS.'
CDPATH= cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" || fail 'Cannot locate the repository directory.'

machine=$(uname -m)
case "$machine" in
    arm64) arch=arm64 ;;
    x86_64)
        # Rosetta can report x86_64 even when the hardware supports arm64.
        arm64_supported=$(sysctl -in hw.optional.arm64) || fail 'Cannot determine the native Mac architecture.'
        case "$arm64_supported" in
            1) arch=arm64 ;;
            0|'') arch=x64 ;;
            *) fail "Unexpected arm64 hardware capability '$arm64_supported'." ;;
        esac
        ;;
    *) fail "Unsupported macOS architecture '$machine'. Use an Apple Silicon or Intel Mac." ;;
esac
rid=osx-$arch
if [[ $arch == arm64 ]]; then platform='Apple Silicon'; else platform='Intel'; fi

sdk_url=https://dotnet.microsoft.com/download/dotnet/10.0
command -v dotnet >/dev/null || fail "Install the macOS $arch .NET 10 SDK and add dotnet to PATH. $sdk_url"
sdk_selection_help='Run dotnet --list-sdks and dotnet --version from the repository root. See the README for selecting .NET 10 with a local global.json.'
sdk_version=$(dotnet --version) || fail "Cannot determine the selected .NET SDK. $sdk_selection_help"
[[ $sdk_version == 10.0.[0-9]* ]] ||
    fail "This build requires .NET 10. The selected SDK is '$sdk_version'. $sdk_selection_help"
sdk_info=$(DOTNET_CLI_UI_LANGUAGE=en-US dotnet --info) || fail "Cannot inspect the selected .NET SDK. $sdk_url"
sdk_arch=$(awk '/^Host:$/ { host = 1 } host && $1 == "Architecture:" { print $2; exit }' <<< "$sdk_info")
if [[ $sdk_arch != "$arch" ]]; then
    fail "The selected .NET SDK runs as ${sdk_arch:-unknown}. Use a native terminal with the macOS $arch .NET 10 SDK first on PATH. $sdk_url"
fi

for app in "${apps[@]}"; do
    project="src/$app/$app.csproj"
    [[ -f $project ]] || fail "Missing project '$project'. Use a complete source checkout."
done

artifacts="$PWD/artifacts/macos"
output_root="$artifacts/$rid"
validate_output_path
mkdir -p -- "$output_root"

# One staging directory keeps concurrent runs from sharing intermediate build files.
staging="$artifacts/.publish"
mkdir -- "$staging" || fail "Cannot create '$staging'. Wait for any running build before removing abandoned staging files."
trap 'rm -rf -- "$staging"' EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

printf 'Detected platform: macOS (%s)\nRuntime identifier: %s\n.NET SDK: %s\n' "$platform" "$rid" "$sdk_version"

for app in "${apps[@]}"; do
    publish_options=()
    launch_args=
    if [[ $app == sip-testing-tool ]]; then
        target=desktop
    else
        target=${app#sip-}
        publish_options=(-p:SipCommandLinePackage=true)
        launch_args=' --help'
    fi

    output="$output_root/$target"
    validate_output_path "$output"

    printf '\nBuilding %s...\n' "$app"
    dotnet publish "src/$app/$app.csproj" --configuration Release --runtime "$rid" \
        --self-contained true --output "$staging/$target" "${publish_options[@]}" || {
        status=$?
        printf 'Publish failed for %s (exit %s).\n' "$app" "$status" >&2
        exit "$status"
    }
    executable="$staging/$target/$app"
    [[ -f $executable && -x $executable ]] || fail "Publish did not produce an executable at '$executable'."
    validate_output_path "$output"
    # Keep the backup outside staging so exit cleanup cannot remove it.
    backup="$output.backup"
    [[ ! -e $backup && ! -L $backup ]] ||
        fail "Backup path '$backup' already exists. See the macOS rebuild recovery instructions in README.md."
    if [[ -d $output ]]; then
        mv -- "$output" "$backup"
    fi
    mv -- "$staging/$target" "$output" || {
        status=$?
        if [[ -d $backup ]]; then
            if [[ -e $output || -L $output ]] || ! mv -- "$backup" "$output"; then
                printf "Error: Could not restore the previous build. It is saved at '%s'. Once '%s' is clear, move the backup there.\n" \
                    "$backup" "$output" >&2
            fi
        fi
        exit "$status"
    }
    if [[ -d $backup ]]; then
        rm -rf -- "$backup"
    fi
    printf 'Launch with %q%s\n' "$output/$app" "$launch_args"
done

trap - EXIT
rmdir -- "$staging"
printf '\nBuild completed successfully.\n'
