#!/bin/bash
set -euo pipefail
umask 077
trap '' HUP

workspace="$1"
app="$2"
identity="$3"
parent_pid="$4"
log="$5"
replacement_identity="$6"
original_assembly_hash="$7"
parent="${app%/*}"
replacement="$workspace/replacement/${app##*/}"
files="$workspace/sip-update-files"
lock="$parent/.sip-update.lock"
executable='Contents/MacOS/sip-testing-tool'
update_helper='Contents/MacOS/sip-update-files'
changed_guidance='The installed application is missing or has changed. Reopen the intended installed app in Finder and check for updates again.'
lock_guidance='Could not lock the update location. Check its permissions and close other copies of the app.'
retain_replacement=false
exec </dev/null >>"$log" 2>&1

fail() { printf 'Update failed: %s\n' "$1" >&2; exit 1; }

bundle_identity() {
    [[ -d "$1" && ! -L "$1" ]] && /usr/bin/stat -f '%d:%i' "$1" 9<&-
}

bundles_match() {
    # The suffix keeps command substitution from trimming newlines in the directory name.
    [[ "$(pwd -P && printf '.')" == "$parent"$'\n.' && "$(bundle_identity "$app")" == "$1" \
        && "$(bundle_identity "$replacement")" == "$2" ]]
}

original_assembly_matches() {
    local assembly="$1/Contents/Resources/sip-testing-tool.dll" digest
    [[ -f "$assembly" && ! -L "$assembly" ]] || return 1
    digest=$(/usr/bin/shasum -a 256 <"$assembly" 9<&-) || return 1
    [[ "${digest%% *}" == "$original_assembly_hash" ]]
}

bundle_idle() {
    local processes status=0
    processes=$(/usr/sbin/lsof -nP -w -a -d txt -F p -- "$1/$executable" 2>&1) || status=$?
    # lsof exits 1 with empty output when no process has the executable open.
    [[ "$status" -eq 1 && -z "$processes" ]] || return 1
    # shortcut: Match names in other logins. Use cross-user paths if distinct copies must update concurrently.
    /bin/ps -A -o uid= -o ucomm= | /usr/bin/awk -v updater_uid="$EUID" '
        $1 != updater_uid && $2 == "sip-testing-tool" {
            print "Another login is running SIP Testing Tool."
            exit 1
        }'
}

finish() {
    local status=$?
    trap - EXIT
    if [[ -e "$replacement" || -L "$replacement" ]]; then
        case "$(bundle_identity "$replacement")" in
            "$identity")
                if [[ "$status" -ne 0 ]]; then
                    printf 'Previous application retained at: %s\n' "$replacement" >&2
                    exit "$status"
                fi ;;
            "$replacement_identity")
                if "$retain_replacement" && [[ "$status" -ne 0 ]]; then
                    printf 'Verified update retained at: %s\n' "$replacement" >&2
                    exit "$status"
                fi ;;
            *)
                printf 'Changed staged application retained at: %s\n' "$replacement" >&2
                exit "$status" ;;
        esac
    fi
    /bin/rm -rf -- "$workspace" 9<&- || printf 'Could not clean update workspace: %s\n' "$workspace" >&2
    exit "$status"
}

trap finish EXIT
trap 'exit 1' INT TERM
printf '\n%s Updating %s\n' "$(/bin/date)" "$app"
printf 'Update workspace: %s\n' "$workspace"
for ((attempt=0; attempt<120; attempt++)); do
    if ! kill -0 "$parent_pid" 2>/dev/null; then break; fi
    /bin/sleep 1
done
if kill -0 "$parent_pid" 2>/dev/null; then fail 'The application did not quit within two minutes.'; fi

# Keep one lock file per installation directory so bundle swaps and path aliases share the same lock.
# Never unlink it. A read-only descriptor lets other users of a shared folder lock the same file.
if [[ ! -e "$lock" && ! -L "$lock" ]]; then
    (umask 022; set -o noclobber; : >"$lock") 2>/dev/null || true
fi
[[ -f "$lock" && ! -L "$lock" ]] || fail "$lock_guidance"
exec 9<"$lock" || fail "$lock_guidance"
"$files" lock <&9 || fail "$lock_guidance"

[[ "$(bundle_identity "$replacement")" == "$replacement_identity" ]] || fail 'The staged application is missing or has changed.'
bundles_match "$identity" "$replacement_identity" || fail "$changed_guidance"
idle_guidance='Another instance is using the installed bundle, or the updater could not check for running copies.'
bundle_idle "$app" 9<&- || fail "$idle_guidance"
[[ -f "$replacement/$executable" && ! -L "$replacement/$executable" && -x "$replacement/$executable" ]] \
    || fail 'The staged application executable is missing or has lost execute permission.'
[[ -f "$replacement/$update_helper" && ! -L "$replacement/$update_helper" && -x "$replacement/$update_helper" ]] \
    || fail 'The staged macOS update helper is missing or has lost execute permission.'
/usr/bin/codesign --verify --deep --strict "$replacement" 9<&- || fail 'The staged application signature is invalid.'
bundle_idle "$app" 9<&- || fail "$idle_guidance"
bundles_match "$identity" "$replacement_identity" && original_assembly_matches "$app" || fail "$changed_guidance"

# The short-lived swap process inherits the lock so a killed shell cannot unlock an in-flight exchange.
"$files" swap "$app" "$replacement" || fail 'Could not exchange the bundles atomically. Use a writable local Applications folder on a volume that supports atomic exchange, or install the update manually.'
retain_replacement=true
bundles_match "$replacement_identity" "$identity" || fail "$changed_guidance"
bundle_idle "$replacement" 9<&- || fail 'The previous application is still in use. Quit all copies and reopen the installed app in Finder.'

# Launch Services must never inherit the lock descriptor.
if ! /usr/bin/open -n "$app" 9<&-; then
    if bundle_idle "$app" 9<&- && bundle_idle "$replacement" 9<&- && bundles_match "$replacement_identity" "$identity" \
        && original_assembly_matches "$replacement" && "$files" swap "$app" "$replacement" \
        && bundles_match "$identity" "$replacement_identity"; then
        retain_replacement=false
        printf 'Restored the previous application.\n'
        /usr/bin/open "$app" 9<&- || printf 'Open the restored app in Finder.\n' >&2
    fi
    fail 'Launch Services could not open the update. Check the log and reopen the application from Finder.'
fi
bundles_match "$replacement_identity" "$identity" || fail "$changed_guidance"
printf 'Replaced the bundle and requested a relaunch.\n'
