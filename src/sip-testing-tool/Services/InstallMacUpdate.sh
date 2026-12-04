#!/bin/bash
set -euo pipefail
umask 077
trap '' HUP

workspace="$1"
app="$2"
identity="$3"
parent_pid="$4"
log="$5"
parent="${app%/*}"
name="${app##*/}"
backup="$workspace/previous/$name"
replacement="$workspace/replacement/$name"
lock="$parent/.sip-update-lock-${identity/:/-}"
own_lock=false
exec </dev/null >>"$log" 2>&1

fail() { printf 'Update failed: %s\n' "$1" >&2; exit 1; }

bundle_idle() {
    local processes status=0
    processes=$(/usr/sbin/lsof -nP -w -a -d txt -F p -- "$1/Contents/MacOS/sip-testing-tool" 2>&1) || status=$?
    # lsof exits 1 with empty output when no process has the executable open.
    [[ "$status" -eq 1 && -z "$processes" ]]
}

# Use the containing directory to keep mv from nesting bundles if a path reappears.
move_into() {
    /bin/mv -n -- "$1" "$2/" && [[ ! -e "$1" && ! -L "$1" ]]
}

finish() {
    local status=$?
    trap - EXIT
    if [[ "$status" -ne 0 && -d "$backup" ]]; then
        if [[ ! -e "$app" && ! -L "$app" ]] && move_into "$backup" "$parent"; then
            printf 'Restored the previous application.\n'
            if bundle_idle "$app"; then
                /usr/bin/open "$app" || printf 'Open the restored app in Finder.\n' >&2
            fi
        else
            printf 'Previous application retained at: %s\n' "$backup" >&2
        fi
    fi
    if [[ "$status" -eq 0 || ! -d "$backup" ]]; then
        /bin/rm -rf -- "$workspace" || printf 'Could not clean update workspace: %s\n' "$workspace" >&2
    fi
    if "$own_lock"; then /bin/rmdir -- "$lock" || true; fi
    exit "$status"
}

trap finish EXIT
trap 'exit 1' INT TERM
printf '\n%s Updating %s\n' "$(/bin/date)" "$app"
for ((attempt=0; attempt<120; attempt++)); do
    if ! kill -0 "$parent_pid" 2>/dev/null; then break; fi
    /bin/sleep 1
done
if kill -0 "$parent_pid" 2>/dev/null; then fail 'The application did not quit within two minutes.'; fi

/bin/mkdir -- "$lock" || fail 'Could not lock the update location. Check its permissions and close other copies of the app.'
own_lock=true
[[ -d "$replacement" && ! -L "$replacement" ]] || fail 'The staged application is missing.'
idle_status=0
bundle_idle "$app" || idle_status=$?
# The suffix keeps command substitution from trimming newlines in the directory name.
[[ "$(pwd -P && printf '.')" == "$parent"$'\n.' && -d "$app" && ! -L "$app" \
    && "$(/usr/bin/stat -f '%d:%i' "$app")" == "$identity" ]] \
    || fail 'The installed application is missing or has changed. Reopen the intended installed app in Finder and check for updates again.'
[[ "$idle_status" -eq 0 ]] || fail 'Another instance is using the installed bundle, or the updater could not check for running copies.'

move_into "$app" "$workspace/previous" || fail 'Could not back up the app. Move it to a writable Applications folder or install the update manually.'
# An executable opened just before the first move still refers to the previous bundle's inode.
bundle_idle "$backup" || fail 'The previous bundle is still in use.'
move_into "$replacement" "$parent" || fail 'Could not move the verified bundle into place.'

if ! /usr/bin/open -n "$app"; then
    if bundle_idle "$app" && move_into "$app" "$workspace/replacement"; then
        printf 'Moved the failed update out of the installation path.\n'
    fi
    fail 'Launch Services could not open the update. Check the log and reopen the application from Finder.'
fi
printf 'Replaced the bundle and requested a relaunch.\n'
