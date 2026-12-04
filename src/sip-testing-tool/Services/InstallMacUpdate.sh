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
parent="${app%/*}"
name="${app##*/}"
backup="$workspace/previous/$name"
replacement="$workspace/replacement/$name"
lock="$parent/.sip-update-lock-${identity/:/-}"
own_lock=false
moving_failed_update=false
changed_guidance='The installed application is missing or has changed. Reopen the intended installed app in Finder and check for updates again.'
exec </dev/null >>"$log" 2>&1

fail() { printf 'Update failed: %s\n' "$1" >&2; exit 1; }

path_exists() { [[ -e "$1" || -L "$1" ]]; }

bundle_identity() {
    [[ -d "$1" && ! -L "$1" ]] && /usr/bin/stat -f '%d:%i' "$1"
}

bundle_idle() {
    local processes status=0
    processes=$(/usr/sbin/lsof -nP -w -a -d txt -F p -- "$1/Contents/MacOS/sip-testing-tool" 2>&1) || status=$?
    # lsof exits 1 with empty output when no process has the executable open.
    [[ "$status" -eq 1 && -z "$processes" ]] || return 1
    # shortcut: Match names in other logins. Use cross-user paths if distinct copies must update concurrently.
    /bin/ps -A -o uid= -o ucomm= | /usr/bin/awk -v updater_uid="$EUID" '
        $1 != updater_uid && $2 == "sip-testing-tool" {
            print "Another login is running SIP Testing Tool."
            exit 1
        }'
}

# Use the containing directory to keep mv from nesting bundles if a path reappears.
move_into() {
    /bin/mv -n -- "$1" "$2/" && ! path_exists "$1"
}

restore_bundle() {
    local bundle="$1" description="$2"
    if path_exists "$app" || ! move_into "$bundle" "$parent"; then
        printf '%s retained at: %s\n' "$description" "$bundle" >&2
        return 1
    fi
    if [[ "$bundle" == "$backup" && "$(bundle_identity "$app")" == "$identity" ]]; then
        printf 'Restored the previous application.\n'
        if bundle_idle "$app"; then
            /usr/bin/open "$app" || printf 'Open the restored app in Finder.\n' >&2
        fi
    else
        printf 'Returned the changed application to its installation path.\n'
    fi
}

finish() {
    local status=$? retain_workspace=false
    trap - EXIT
    if [[ "$status" -ne 0 ]]; then
        if path_exists "$replacement" && [[ "$(bundle_identity "$replacement")" != "$replacement_identity" ]]; then
            if "$moving_failed_update"; then
                restore_bundle "$replacement" 'Application that changed during rollback' || retain_workspace=true
            else
                printf 'Changed staged application retained at: %s\n' "$replacement" >&2
                retain_workspace=true
            fi
        fi
        if path_exists "$backup"; then
            restore_bundle "$backup" 'Previous application' || retain_workspace=true
        fi
    fi
    if ! "$retain_workspace"; then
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
[[ "$(bundle_identity "$replacement")" == "$replacement_identity" ]] || fail 'The staged application is missing or has changed.'
idle_status=0
bundle_idle "$app" || idle_status=$?
# The suffix keeps command substitution from trimming newlines in the directory name.
[[ "$(pwd -P && printf '.')" == "$parent"$'\n.' && "$(bundle_identity "$app")" == "$identity" ]] || fail "$changed_guidance"
[[ "$idle_status" -eq 0 ]] || fail 'Another instance is using the installed bundle, or the updater could not check for running copies.'

move_into "$app" "$workspace/previous" || fail 'Could not back up the app. Move it to a writable Applications folder or install the update manually.'
# Check the bundle that moved in case the installation path changed after the last check.
[[ "$(bundle_identity "$backup")" == "$identity" ]] || fail "$changed_guidance"
# An executable opened just before the first move still refers to the previous bundle's inode.
bundle_idle "$backup" || fail 'The previous bundle is still in use.'
move_into "$replacement" "$parent" || fail 'Could not move the verified bundle into place.'

[[ "$(bundle_identity "$app")" == "$replacement_identity" ]] || fail "$changed_guidance"
if ! /usr/bin/open -n "$app"; then
    if bundle_idle "$app" && [[ "$(bundle_identity "$app")" == "$replacement_identity" ]]; then
        moving_failed_update=true
        if move_into "$app" "$workspace/replacement" && [[ "$(bundle_identity "$replacement")" == "$replacement_identity" ]]; then
            printf 'Moved the failed update out of the installation path.\n'
        fi
    fi
    fail 'Launch Services could not open the update. Check the log and reopen the application from Finder.'
fi
[[ "$(bundle_identity "$app")" == "$replacement_identity" ]] || fail "$changed_guidance"
printf 'Replaced the bundle and requested a relaunch.\n'
