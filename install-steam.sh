#!/bin/bash
# Installs the FFVI Co-op launcher on a Steam Deck, Bazzite or another Linux computer, and adds it to Steam.
# Run it in Desktop Mode, and again to update. No administrator rights are needed.
#
#   install-steam.sh               install or update
#   install-steam.sh --file FILE   the same, with a download you already have
#   install-steam.sh --remove      take the launcher away again; saves and the mod in the game stay
set -euo pipefail

main() {
  repo=Arynem/ffvi-coop asset=ffvi-coop-linux-x64.tar.gz
  data=${XDG_DATA_HOME:-$HOME/.local/share}
  dir=$data/ffvi-coop entry=$data/applications/ffvi-coop.desktop file='' tmp=''
  trap '[ -z "$tmp" ] || rm -rf "$tmp"' EXIT

  [ "$(id -u)" != 0 ] || die "Run this as your normal user, without sudo."
  case ${1:-} in
    '') ;;
    --remove) remove; return ;;
    --file) file=${2:?--file needs the path of the download}; [ -f "$file" ] || die "$file does not exist." ;;
    *) die "Usage: $0 [--file FILE | --remove]" ;;
  esac
  [ "$(uname -sm)" = "Linux x86_64" ] || die "This is for 64-bit Linux on a PC or Steam Deck."
  for c in curl tar python3 sha256sum; do command -v $c >/dev/null || die "$c is missing. Install it and try again."; done
  if running; then die "The launcher is open. Close the game and the launcher first."; fi

  mkdir -p "$data/applications"
  tmp=$(mktemp -d "$data/ffvi-coop.new.XXXXXX")
  [ -n "$file" ] || download
  tar xzf "$file" -C "$tmp" || die "The download is damaged. Try again."
  [ -x "$tmp/ffvi-coop/ffvi-coop" ] && [ -d "$tmp/ffvi-coop/mod" ] || die "The download is not what was expected."
  [[ $("$tmp/ffvi-coop/ffvi-coop" --help 2>&1) == *'opens the launcher'* ]] || die "The launcher doesn't run on this system."
  write_play "$tmp/ffvi-coop/play"
  if [ -e "$dir" ]; then ours || die "$dir exists and is something else, so nothing was changed."; mv "$dir" "$tmp/old"; fi
  mv "$tmp/ffvi-coop" "$dir"
  write_entry
  echo "Installed in $dir"
  browser
  add_to_steam
  echo
  echo "Next: start FINAL FANTASY VI from Steam once if you never have, then open FFVI Co-op and press Install mod (or Update mod)."
}

die() { echo "$*" >&2; exit 1; }
ours() { [ -f "$dir/ffvi-coop" ] && [ -d "$dir/mod" ]; }
running() { local p; for p in /proc/[0-9]*/exe; do [ "$(readlink "$p" 2>/dev/null)" != "$dir/ffvi-coop" ] || return 0; done; return 1; }

download() {
  echo "Looking for the newest version..."
  # Early versions are marked as previews, which GitHub's "latest" leaves out.
  curl -fsSL "https://api.github.com/repos/$repo/releases?per_page=10" -o "$tmp/releases" || die "Could not reach GitHub."
  local found
  found=$(python3 -I - "$tmp/releases" "$asset" <<'P'
import json, sys
for r in json.load(open(sys.argv[1])):
    for a in r["assets"]:
        if a["name"] == sys.argv[2] and not r["draft"]:
            print(r["tag_name"], a["browser_download_url"], (a.get("digest") or "").removeprefix("sha256:") or "-")
            sys.exit()
P
  )
  [ -n "$found" ] || die "Found no version to download."
  local tag url sum
  read -r tag url sum <<< "$found"
  echo "Downloading $tag..."
  file=$tmp/$asset
  curl -fL --progress-bar "$url" -o "$file" || die "The download failed. Try again."
  [ "$sum" = - ] || echo "$sum  $file" | sha256sum -c --quiet - || die "The download is damaged. Try again."
}

write_entry() {
  # Steam reads the name and program from this file, and it puts the launcher in the desktop's menu too.
  cat > "$entry" <<D
[Desktop Entry]
Type=Application
Name=FFVI Co-op
Comment=Play FINAL FANTASY VI together
Exec="$dir/play"
Icon=applications-games
Categories=Game;
Terminal=false
D
  chmod +x "$entry"
}

browser() {
  "$dir/play" --has-browser && return
  echo "The launcher is a page in a web browser, and none was found."
  local yes=n
  if command -v flatpak >/dev/null && { : < /dev/tty; } 2>/dev/null; then read -rp "Install Firefox from Flathub? [y/N] " yes < /dev/tty; fi
  case $yes in [yY]*) flatpak install -y flathub org.mozilla.firefox || echo "That didn't work. Install a browser from the app store." ;; *) echo "Install one, such as Firefox, from the app store." ;; esac
}

in_steam() { grep -qsaF "$dir/play" "$HOME"/.local/share/Steam/userdata/*/config/shortcuts.vdf "$HOME"/.var/app/com.valvesoftware.Steam/.local/share/Steam/userdata/*/config/shortcuts.vdf; }

add_to_steam() {
  if in_steam; then echo "FFVI Co-op is already in your Steam library."; return; fi
  local how="In Steam, choose Games > Add a Non-Steam Game, tick FFVI Co-op and press Add."
  if ! pgrep -x steam >/dev/null; then echo "Steam isn't running, so FFVI Co-op is not in your library yet. Start Steam and run this again, or: $how"; return; fi
  echo "Adding FFVI Co-op to your Steam library..."
  # What "Add to Steam" on SteamOS does: Steam takes such a request only while this file is there.
  local url
  url=steam://addnonsteamgame/$(python3 -I -c 'import sys, urllib.parse; print(urllib.parse.quote(sys.argv[1], safe=""))' "$entry")
  touch /tmp/addnonsteamgamefile
  if command -v steam >/dev/null; then steam "$url" >/dev/null 2>&1 & else xdg-open "$url" >/dev/null 2>&1 & fi
  local i
  for i in {1..15}; do sleep 1; if in_steam; then echo "Done. You'll find it in your library under Non-Steam, also in Game Mode."; return; fi; done
  echo "Look for FFVI Co-op in your Steam library. If it isn't there: $how"
}

remove() {
  if [ ! -e "$dir" ]; then echo "The launcher is not installed."; return; fi
  ours || die "$dir is something else, so nothing was removed."
  if running; then die "The launcher is open. Close the game and the launcher first."; fi
  rm -rf "$dir"; rm -f "$entry"
  echo "Removed the launcher. Your saves and settings are still there, and so is the mod in the game's folder."
  echo "In Steam, right-click FFVI Co-op and choose Manage > Remove non-Steam game from your library."
}

write_play() {
  cat > "$1" <<'P'
#!/bin/bash
# Starts the FFVI Co-op launcher from Steam.
#
# Game Mode shows one window at a time, but the launcher is a page in a browser and every player has a window.
# So there, all of them open on a small desktop of their own (KDE's window manager), which Game Mode sees as one window.
here=$(cd "$(dirname "$0")" && pwd)
unset LD_PRELOAD LD_LIBRARY_PATH # Steam's own libraries, which other programs can't use

# Prints the command for a browser window of our own, one part per line.
browser() {
  local id f
  for id in org.mozilla.firefox com.google.Chrome org.chromium.Chromium com.brave.Browser com.microsoft.Edge app.zen_browser.zen io.gitlab.librewolf-community; do
    flatpak info "$id" >/dev/null 2>&1 || continue
    f=$HOME/.var/app/$id/ffvi-coop
    case $id in
      *firefox | *zen | *librewolf*) mkdir -p "$f"; printf '%s\n' flatpak run "$id" --new-instance --profile "$f" "$1" ;;
      *) printf '%s\n' flatpak run "$id" --user-data-dir="$f" --no-first-run --start-maximized --app="$1" ;;
    esac
    return
  done
  f=${XDG_CACHE_HOME:-$HOME/.cache}/ffvi-coop/browser
  for id in firefox librewolf; do command -v $id >/dev/null || continue; mkdir -p "$f"; printf '%s\n' $id --new-instance --profile "$f" "$1"; return; done
  for id in chromium google-chrome-stable brave; do command -v $id >/dev/null || continue; printf '%s\n' $id --user-data-dir="$f" --no-first-run --start-maximized --app="$1"; return; done
  return 1
}

# Runs the launcher until its window is closed.
inside() {
  local out url='' own='' window='' command i
  out=$(mktemp)
  "$here/ffvi-coop" --no-browser > "$out" 2>&1 &
  local pid=$!
  for i in {1..50}; do url=$(grep -om1 'http://127[^ ]*' "$out") && break; sleep 0.1; done
  grep -q '^Launcher:' "$out" && own=1 # or one was open already, and stays
  rm -f "$out"
  [ -n "$url" ] || return 1
  active() { curl -fs -m 3 "${url}state" | grep -q '"active":true'; }
  finish() {
    trap - TERM INT HUP EXIT
    [ -n "$own" ] || return
    active && curl -fs -m 3 -X POST -d x= "${url}stop" >/dev/null
    for i in {1..25}; do active || break; sleep 1; done
    kill "$pid" $window 2>/dev/null
    pkill -f -- "$url" # a browser from Flatpak outlives its starter; only ours has this address
  }
  trap 'finish; exit' TERM INT HUP EXIT
  mapfile -t command < <(browser "$url")
  [ ${#command[@]} -gt 0 ] || return 1
  "${command[@]}" >/dev/null 2>&1 &
  window=$!
  wait $window
  while active; do sleep 1; done
  finish
}

case ${1:-} in
  --has-browser) browser x >/dev/null; exit ;;
esac
if [ -n "${FFVI_COOP_OPENED:-}" ]; then echo $$ > "$FFVI_COOP_OPENED"; unset FFVI_COOP_OPENED; inside; exit; fi # on the small desktop

if [ -n "${GAMESCOPE_WAYLAND_DISPLAY:-}${FFVI_COOP_NESTED:-}" ] || [ "${XDG_CURRENT_DESKTOP:-}" = gamescope ]; then
  if command -v kwin_wayland >/dev/null && command -v dbus-run-session >/dev/null; then
    size=${FFVI_COOP_NESTED:-$(xdpyinfo 2>/dev/null | awk '/dimensions:/ { print $2; exit }')}
    [[ $size =~ ^[0-9]+x[0-9]+$ ]] || size=$(xrandr 2>/dev/null | grep -oP 'current \K\d+ x \d+' | tr -d ' ')
    [[ $size =~ ^[0-9]+x[0-9]+$ ]] || size=1280x800
    opened=$(mktemp -u)
    # Its own message bus, so that nothing opens on the wrong desktop.
    FFVI_COOP_OPENED=$opened dbus-run-session kwin_wayland --xwayland --no-lockscreen --width "${size%x*}" --height "${size#*x}" --exit-with-session "$here/play" &
    desktop=$!
    # Steam's "Exit game" only reaches us. The inside closes the game first, and the desktop goes with it.
    trap 'kill "$(cat "$opened" 2>/dev/null)" 2>/dev/null || kill $desktop 2>/dev/null' TERM INT HUP
    while kill -0 $desktop 2>/dev/null; do wait $desktop; done
    if [ -e "$opened" ]; then rm -f "$opened"; exit; fi
    echo "The small desktop didn't open, so windows show one at a time." >&2
  fi
  inside
  exit
fi
exec "$here/ffvi-coop"
P
  chmod +x "$1"
}

# Everything is read before anything runs, so a download of this script that stops halfway does nothing.
main "$@"
