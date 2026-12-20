#!/bin/bash
# update_on_start.sh — put a release staged by the web UI in place before the server starts.
#
#   update_on_start.sh <install_root>
#
# The unit runs this as ExecStartPre, as the service user, from <install_root>/bin
# (install.sh copies it there, so it survives the swap of app/). No root is needed:
# the updater (Services/UpdateService.cs) downloads and verifies a release into
# update/staging/openscanner-ai, writes "ready" to update/state and exits, and systemd's
# Restart=always brings the service back through here.
#
#   update/state      ready      a verified release is waiting to be swapped in
#                     trying-1   the new release has been started once
#                     trying-2   ... twice
#   update/failed     version and reason of the last update that did not take
#
# The server deletes update/state once it has stayed up. A release that goes down twice
# before that is rolled back to app.prev on the next start and kept in app.failed.
#
# Every step can be repeated after a power cut. It always exits 0: whatever went wrong,
# starting whichever release is in app/ beats not starting.
set -u

HOME_DIR="${1:?install root required}"
APP="$HOME_DIR/app"
PREV="$HOME_DIR/app.prev"
UPDATE="$HOME_DIR/update"
STATE="$UPDATE/state"
FAILED="$UPDATE/failed"
NEW="$UPDATE/staging/openscanner-ai"

log() { echo "[update-on-start] $*"; }
version() { cat "$1/VERSION" 2> /dev/null || echo unknown; }
set_state() { echo "$1" > "$STATE.tmp" && mv -f "$STATE.tmp" "$STATE"; }
give_up() {
    log "ERROR: $2"
    printf '%s\n%s\n' "$1" "$2" > "$FAILED"
    rm -rf "$UPDATE/staging" "$STATE"
}

swap_in() {
    if [ -d "$NEW" ]; then
        local new_version
        new_version=$(version "$NEW")
        if [ ! -x "$NEW/server/OpenScanner.AIServer" ]; then
            give_up "$new_version" "The staged release is incomplete."
            return
        fi
        # Without app/, an earlier run was cut off between the two moves and app.prev
        # is the only working release: leave it alone.
        if [ -d "$APP" ]; then
            if ! rm -rf "$PREV" || ! mv "$APP" "$PREV"; then
                give_up "$new_version" "Could not move the current release aside."
                return
            fi
        fi
        if ! mv "$NEW" "$APP"; then
            mv "$PREV" "$APP"
            give_up "$new_version" "Could not move the new release into place."
            return
        fi
    fi
    log "Starting $(version "$APP")"
    set_state trying-1
}

roll_back() {
    if [ ! -d "$PREV" ]; then
        log "ERROR: no previous release to roll back to"
        rm -f "$STATE"
        return
    fi
    local bad_version
    bad_version=$(version "$HOME_DIR/app.failed")
    if [ -d "$APP" ]; then
        bad_version=$(version "$APP")
        rm -rf "$HOME_DIR/app.failed"
        mv "$APP" "$HOME_DIR/app.failed" || { rm -f "$STATE"; return; }
    fi
    mv "$PREV" "$APP"
    give_up "$bad_version" "It did not stay up, so the previous release was restored."
}

case "$(cat "$STATE" 2> /dev/null)" in
    ready) swap_in ;;
    trying-1) set_state trying-2 ;;
    trying-2) roll_back ;;
esac

if [ ! -d "$APP" ] && [ -d "$PREV" ]; then
    log "app/ is missing; restoring the previous release"
    mv "$PREV" "$APP"
fi
exit 0
