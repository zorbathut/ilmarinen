#!/usr/bin/env bash
set -euo pipefail

# Builds the tray, installs it for this user, and starts it at every login (and now).
# Usage: ./install.sh --server <public server URL> --worker <worker name> [--worker <worker name>]...

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
INSTALL_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/ilmarinen-tray"
AUTOSTART_FILE="${XDG_CONFIG_HOME:-$HOME/.config}/autostart/ilmarinen-tray.desktop"
# Where this first run logs; started at login, it logs to the session's journal.
LOG_FILE="${XDG_STATE_HOME:-$HOME/.local/state}/ilmarinen-tray.log"

if [ $# -eq 0 ]; then
    echo "usage: $0 --server <public server URL> --worker <worker name> [--worker <worker name>]..." >&2
    exit 2
fi

# An argument in a desktop entry's Exec: double-quoted, with " ` $ and \ backslash-escaped, then every backslash doubled again by the string escape the spec applies first, and % doubled since it starts a field code.
desktop_quote() {
    local s=$1 bs='\'
    s=${s//"$bs"/"$bs$bs$bs$bs"}
    s=${s//\"/"$bs$bs\""}
    s=${s//\`/"$bs$bs\`"}
    s=${s//\$/"$bs$bs\$"}
    s=${s//%/%%}
    printf '"%s"' "$s"
}

# Self-contained, so it needs no .NET runtime on the desktop. Built beside the install and swapped in, so a failed build leaves the old one working.
echo "Building the tray..."
rm -rf "$INSTALL_DIR.new"
dotnet publish "$REPO_ROOT/src/Ilmarinen.Tray/Ilmarinen.Tray.csproj" -c Release --use-current-runtime --self-contained -o "$INSTALL_DIR.new"

# The old tray runs from the directory being replaced, so it stops first.
if pkill -u "$(id -u)" -x ilmarinen-tray; then
    for _ in $(seq 50); do
        pgrep -u "$(id -u)" -x ilmarinen-tray > /dev/null || break
        sleep 0.1
    done
fi
rm -rf "$INSTALL_DIR"
mv "$INSTALL_DIR.new" "$INSTALL_DIR"
echo "Installed into $INSTALL_DIR"

# The tray checks its arguments itself; ask it now, so a mistake shows here rather than silently at the next login.
echo "Starting the tray..."
mkdir -p "$(dirname "$LOG_FILE")"
setsid "$INSTALL_DIR/ilmarinen-tray" "$@" > "$LOG_FILE" 2>&1 < /dev/null &
pid=$!
sleep 2
if ! kill -0 "$pid" 2>/dev/null; then
    wait "$pid" || status=$?
    echo "error: the tray exited at once (status ${status:-0}):" >&2
    cat "$LOG_FILE" >&2
    exit 1
fi
echo "Running (pid $pid), logging to $LOG_FILE."

# Only once it has started, so arguments it refuses never reach the next login.
exec_line=$(desktop_quote "$INSTALL_DIR/ilmarinen-tray")
for arg in "$@"; do
    exec_line+=" $(desktop_quote "$arg")"
done

mkdir -p "$(dirname "$AUTOSTART_FILE")"
cat > "$AUTOSTART_FILE" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Ilmarinen tray
Comment=Shows whether this machine's Ilmarinen worker is running a job, and punts it
Exec=$exec_line
Terminal=false
X-KDE-autostart-phase=2
DESKTOP
echo "Wrote $AUTOSTART_FILE"
