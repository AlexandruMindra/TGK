#!/usr/bin/env bash
# tgk-server-manage: installs tgk-server on a Linux machine or container (LXC, VM) with systemd, then keeps it up to
# date from TGK's server releases and backs it up every day. Run as root. Documentation: docs/SERVER.md.
#
#   tgk-server-manage install [--known-proxy <ip|cidr>] [--listen <host:port>] [--no-auto-update]
#                             [--keep-backups <n>] [--open-registration]
#   tgk-server-manage update [--force]     Install the newest server release if it is newer (the daily timer runs this)
#   tgk-server-manage rollback [--yes]     Go back to the version before the last update, with its database snapshot
#   tgk-server-manage backup               Back up the database now (the daily timer runs this)
#   tgk-server-manage status               Version, service, timers, last update and backups
#   tgk-server-manage uninstall            Remove the service, timers and programs; keeps the data and the backups
#
# An update stops the server, snapshots the database, switches to the new version and checks that it answers. If it
# does not, the update is rolled back (previous version and the snapshot) and that version is skipped from then on.
# Updates never cross a MAJOR version on their own (that may need a step by hand: see the release notes).
set -euo pipefail

REPO="AlexandruMindra/TGK"
# Where releases are downloaded from. Tests point this at a local copy laid out the same way:
# <base>/download/server/tgk-server.version (the newest server version: the rolling "server" pointer release) and
# <base>/download/server-v<version>/<file> (the immutable release server-v<version>).
RELEASES="${TGK_RELEASE_BASE:-https://github.com/$REPO/releases}"

PREFIX=/opt/tgk                  # releases/<version>/tgk-server, current -> releases/<version>, VERSION, PREVIOUS...
DATA=/var/lib/tgk                # tgk.db, .bundle (the single-file executable unpacks its native libraries here)
BACKUPS=/var/backups/tgk         # daily/ (kept: TGK_KEEP_BACKUPS), updates/ (snapshots taken before updates)
CONFIG_DIR=/etc/tgk
CONFIG="$CONFIG_DIR/server.env"
SELF=/usr/local/sbin/tgk-server-manage
WRAPPER=/usr/local/bin/tgk-server
UNITS=/etc/systemd/system
LOCK=/run/tgk-server-manage.lock
SERVICE_USER=tgk
KEEP_RELEASES=3                  # in /opt/tgk/releases, the current and the previous one included
KEEP_UPDATE_SNAPSHOTS=5
SNAPSHOT_MARGIN_KB=10240         # free space wanted beyond the database's size before a snapshot
ENV_HEALTH_TIMEOUT="${TGK_HEALTH_TIMEOUT:-}" # the environment wins over server.env

LAST_ERROR=""
log() { printf '%s\n' "$*"; }
die() { LAST_ERROR="$*"; printf 'tgk-server-manage: %s\n' "$*" >&2; exit 1; }

need_root() { [ "$(id -u)" -eq 0 ] || die "run this as root (sudo)."; }

# One tgk-server-manage at a time (install, update, rollback, backup; the timers run some of them).
take_lock() {
  exec 9> "$LOCK"
  if ! flock -n 9; then
    log "Waiting for another tgk-server-manage to finish..." >&2
    flock -w 900 9 || die "another tgk-server-manage is still running."
  fi
}

rid() {
  case "$(uname -m)" in
    x86_64 | amd64) echo linux-x64 ;;
    aarch64 | arm64) echo linux-arm64 ;;
    *) die "unsupported CPU architecture $(uname -m) (supported: x86_64, aarch64)." ;;
  esac
}

# HTTPS only, redirects included (GitHub sends the files from another host).
curl_get() { curl -fsSL --proto '=https' --proto-redir '=https' --retry 3 --retry-delay 5 --connect-timeout 20 "$@"; }

fetch() { curl_get -o "$2" "$1"; } # url dest

# The version (X.Y.Z) of the newest server release, from the rolling "server" pointer release.
latest_version() {
  local v
  v=$(curl_get "$RELEASES/download/server/tgk-server.version" | tr -d '[:space:]') || return 1
  [[ "$v" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { printf 'tgk-server-manage: unexpected server version %q\n' "$v" >&2; return 1; }
  echo "$v"
}

installed_version() { cat "$PREFIX/VERSION" 2>/dev/null || true; }

major() { echo "${1%%.*}"; }

# Newer by MAJOR.MINOR.PATCH.
is_newer() { # candidate current
  local a b
  a=$(echo "${1%%[-+]*}" | awk -F. '{ printf "%05d%05d%05d", $1, $2, $3 }')
  b=$(echo "${2%%[-+]*}" | awk -F. '{ printf "%05d%05d%05d", $1, $2, $3 }')
  [[ "$a" > "$b" ]]
}

# server.env is read by systemd (EnvironmentFile=) and here. It is parsed, never run: KEY=VALUE lines, # comments,
# whitespace around the value trimmed and one pair of surrounding quotes removed, as systemd does; so
# TGK_EXTRA_ARGS=--rate-limit 40 means the same to both.
load_config() {
  TGK_URLS="http://127.0.0.1:5080"
  TGK_DB="$DATA/tgk.db"
  TGK_KNOWN_PROXIES=""
  TGK_EXTRA_ARGS=""
  TGK_KEEP_BACKUPS=14
  TGK_AUTO_UPDATE=1
  TGK_HEALTH_TIMEOUT=120
  if [ -f "$CONFIG" ]; then
    local line key value
    while IFS= read -r line || [ -n "$line" ]; do
      line="${line%$'\r'}"
      [[ "$line" =~ ^[[:space:]]*([A-Za-z_][A-Za-z0-9_]*)[[:space:]]*=(.*)$ ]] || continue
      key="${BASH_REMATCH[1]}"
      value="${BASH_REMATCH[2]}"
      value="${value#"${value%%[![:space:]]*}"}"
      value="${value%"${value##*[![:space:]]}"}"
      if [ "${#value}" -ge 2 ] && [[ "$value" == \"*\" || "$value" == \'*\' ]]; then
        value="${value:1:${#value}-2}"
      fi
      case "$key" in
        TGK_URLS | TGK_DB | TGK_KNOWN_PROXIES | TGK_EXTRA_ARGS | TGK_KEEP_BACKUPS | TGK_AUTO_UPDATE | TGK_HEALTH_TIMEOUT)
          printf -v "$key" '%s' "$value" ;;
      esac
    done < "$CONFIG"
  fi
  [ -n "$ENV_HEALTH_TIMEOUT" ] && TGK_HEALTH_TIMEOUT="$ENV_HEALTH_TIMEOUT"
  [[ "$TGK_HEALTH_TIMEOUT" =~ ^[1-9][0-9]*$ ]] || die "TGK_HEALTH_TIMEOUT must be a number of seconds (got '$TGK_HEALTH_TIMEOUT')."
  [[ "$TGK_KEEP_BACKUPS" =~ ^[1-9][0-9]*$ ]] || die "TGK_KEEP_BACKUPS in $CONFIG must be a number (got '$TGK_KEEP_BACKUPS')."
  [ -n "$TGK_DB" ] || die "TGK_DB in $CONFIG is empty."
}

# Sets KEY=value in server.env, so that systemd and load_config read the same value back.
set_config() { # key value
  case "$2" in
    *[\"\'\\\$\`]* | *$'\n'* | *$'\r'*) die "the value '$2' for $1 contains a character server.env can't hold (quotes, \\, \$, \`)." ;;
  esac
  local line="$1=$2"
  [[ "$2" =~ [[:space:]] ]] && line="$1=\"$2\""
  local tmp
  tmp=$(mktemp "$CONFIG_DIR/.server.env.XXXXXX")
  K="$1" L="$line" awk '
    BEGIN { k = ENVIRON["K"]; l = ENVIRON["L"] }
    { s = $0; sub(/^[ \t]*/, "", s) }
    index(s, k) == 1 && substr(s, length(k) + 1) ~ /^[ \t]*=/ { if (!done) print l; done = 1; next }
    { print }
    END { if (!done) print l }
  ' "$CONFIG" > "$tmp" || { rm -f "$tmp"; die "could not update $CONFIG."; }
  cat "$tmp" > "$CONFIG" # keeps the file's owner and mode
  rm -f "$tmp"
}

# The address the health check calls: the first listen URL, with a wildcard host replaced by loopback.
health_url() {
  local url="${TGK_URLS%%;*}"
  url=$(echo "$url" | sed -E 's#//(0\.0\.0\.0|\*|\+|\[::\])(:|/|$)#//127.0.0.1\2#')
  echo "${url%/}/api/info"
}

# Runs the server executable as the service user (admin commands, backups, version checks).
as_service() { # executable args...
  local exe="$1"
  shift
  runuser -u "$SERVICE_USER" -- env DOTNET_BUNDLE_EXTRACT_BASE_DIR="$DATA/.bundle" TGK_DB="$TGK_DB" "$exe" "$@"
}

# Downloads tgk-server and this script of <version> into releases/<version> and checks them against the release's
# SHA-256 sums.
download_release() { # version
  local version="$1" dir="$PREFIX/releases/$1" tmp="$PREFIX/.download" rid
  rid=$(rid)
  rm -rf "$tmp"
  mkdir -p "$tmp"
  local base="$RELEASES/download/server-v$version"
  fetch "$base/tgk-server-SHA256SUMS" "$tmp/SHA256SUMS" || die "could not download the checksums of $version."
  fetch "$base/tgk-server-$rid" "$tmp/tgk-server-$rid" || die "could not download tgk-server-$rid $version."
  fetch "$base/tgk-server-manage.sh" "$tmp/tgk-server-manage.sh" || die "could not download tgk-server-manage.sh $version."
  # Both files must be listed, and match.
  grep -E " \*?(tgk-server-$rid|tgk-server-manage\.sh)\$" "$tmp/SHA256SUMS" > "$tmp/expected" || true
  if [ "$(wc -l < "$tmp/expected")" -ne 2 ] || ! (cd "$tmp" && sha256sum -c --status expected); then
    rm -rf "$tmp"
    die "the downloaded files of $version do not match their SHA-256 checksums; nothing was changed."
  fi
  rm -rf "$dir"
  mkdir -p "$dir"
  install -m 0755 "$tmp/tgk-server-$rid" "$dir/tgk-server"
  install -m 0755 "$tmp/tgk-server-manage.sh" "$dir/tgk-server-manage"
  rm -rf "$tmp"
  # It must start and be the version it claims.
  local reported
  reported=$(as_service "$dir/tgk-server" --version 2>&1) || die "tgk-server $version does not start on this system: $reported"
  [ "$reported" = "$version" ] || die "the downloaded tgk-server says it is '$reported', expected $version."
}

# Waits up to TGK_HEALTH_TIMEOUT seconds for /api/info to answer with exactly this version.
wait_healthy() { # version
  local url body deadline=$((SECONDS + TGK_HEALTH_TIMEOUT)) insecure=()
  url=$(health_url)
  # Serving HTTPS itself (--cert), its certificate names the public host, not loopback: skip the name check there only.
  [[ "$url" == https://127.0.0.1[:/]* || "$url" == https://localhost[:/]* || "$url" == "https://[::1]"* ]] && insecure=(-k)
  while [ "$SECONDS" -lt "$deadline" ]; do
    if body=$(curl -fsS "${insecure[@]}" --max-time 3 "$url" 2>/dev/null) && [[ "$body" == *"\"version\":\"$1\""* ]]; then
      return 0
    fi
    # 226/NAMESPACE (a container that can't set up the sandbox) does not go away by waiting.
    [ "$(systemctl show -p ExecMainStatus --value tgk-server 2>/dev/null || true)" = 226 ] && return 1
    sleep 1
  done
  return 1
}

# Free space for a snapshot of the database next to the snapshots, checked before the server is stopped.
check_snapshot_space() {
  local need=$SNAPSHOT_MARGIN_KB f free where="$BACKUPS/updates"
  for f in "$TGK_DB" "$TGK_DB-wal" "$TGK_DB-shm"; do
    if [ -f "$f" ]; then need=$((need + $(stat -c %s "$f") / 1024 + 1)); fi
  done
  [ -e "$where" ] || where="$BACKUPS"
  free=$(df -Pk "$where" 2>/dev/null | awk 'NR == 2 { print $4 }')
  [[ "$free" =~ ^[0-9]+$ ]] || die "could not check the free space in $where; nothing was changed."
  [ "$free" -ge "$need" ] || die "not enough free space in $where for a snapshot of the database ($((need / 1024)) MB needed, $((free / 1024)) MB free); nothing was changed."
}

# Copies the (stopped) database to updates/<time>-<label> and sets SNAP to it. A snapshot that could not be written
# completely is removed and the function fails; a complete one is marked with .complete.
SNAP=""
snapshot() { # label
  SNAP="$BACKUPS/updates/$(date -u +%Y%m%dT%H%M%SZ)-$1"
  if ! mkdir -p "$SNAP" || ! chmod 700 "$BACKUPS/updates"; then
    rm -rf "$SNAP"
    return 1
  fi
  local f copy
  for f in "$TGK_DB" "$TGK_DB-wal" "$TGK_DB-shm"; do
    [ -f "$f" ] || continue
    copy="$SNAP/$(basename "$f")"
    if ! cp -a "$f" "$SNAP/" || [ "$(stat -c %s "$f")" != "$(stat -c %s "$copy" 2>/dev/null)" ]; then
      rm -rf "$SNAP"
      return 1
    fi
  done
  if ! sync "$SNAP"/* 2>/dev/null; then sync; fi
  touch "$SNAP/.complete" || { rm -rf "$SNAP"; return 1; }
}

# Puts a snapshot's files in place of the database. They are copied next to it first, so a failed copy leaves the
# database as it was.
restore_snapshot() { # dir
  local data tmp f
  [ -f "$1/.complete" ] || return 1
  data=$(dirname "$TGK_DB")
  tmp="$data/.restore"
  rm -rf "$tmp"
  mkdir "$tmp" || return 1
  for f in "$1"/*; do
    if [ -f "$f" ] && ! cp -a "$f" "$tmp/"; then
      rm -rf "$tmp"
      return 1
    fi
  done
  rm -f "$TGK_DB" "$TGK_DB-wal" "$TGK_DB-shm"
  for f in "$tmp"/*; do
    if [ -f "$f" ]; then mv -f "$f" "$data/"; fi
  done
  rm -rf "$tmp"
}

switch_to() { # version
  ln -sfn "releases/$1" "$PREFIX/current"
  echo "$1" > "$PREFIX/VERSION"
}

# Keeps KEEP_RELEASES releases (the current and the previous one always among them) and the newest snapshots.
prune() {
  local current previous keep=0
  current=$(installed_version)
  previous=$(cat "$PREFIX/PREVIOUS" 2>/dev/null || true)
  [ -n "$current" ] && [ -d "$PREFIX/releases/$current" ] && keep=$((keep + 1))
  [ -n "$previous" ] && [ "$previous" != "$current" ] && [ -d "$PREFIX/releases/$previous" ] && keep=$((keep + 1))
  { ls -1t "$PREFIX/releases" 2>/dev/null || true; } | { grep -vxF -e "$current" -e "${previous:-$current}" || true; } \
    | tail -n +$((KEEP_RELEASES - keep + 1)) | while read -r old; do rm -rf "${PREFIX:?}/releases/$old"; done
  { ls -1dt "$BACKUPS"/updates/*/ 2>/dev/null || true; } | tail -n +$((KEEP_UPDATE_SNAPSHOTS + 1)) \
    | while read -r old; do rm -rf "$old"; done
}

# Writes the units with the given release's copy of this script (so unit changes ship with the release), or with
# this one. Every version of this script must keep the "write-units" command.
units_of() { # version
  local script="$PREFIX/releases/$1/tgk-server-manage"
  if [ -x "$script" ] && [ "$script" != "$0" ] && "$script" write-units; then return 0; fi
  write_units
  systemctl daemon-reload
}

# Result of the last update attempt, for "status".
record_update() { # text
  printf '%s: %s\n' "$(date -u '+%Y-%m-%d %H:%M UTC')" "$1" > "$PREFIX/LAST_UPDATE" 2>/dev/null || true
}

# While an update has the server stopped or switched, an exit for whatever reason (an error, a signal) starts it
# again: on the previous release if the switch had not completed.
UPDATE_PHASE="" # stopped | switched | rollback
UPDATE_FROM=""
UPDATE_TO=""
UPDATE_RESULT=""
update_exit() {
  local status=$?
  if [ -n "$UPDATE_PHASE" ]; then
    local version="$UPDATE_FROM"
    [ "$UPDATE_PHASE" = switched ] && version="$UPDATE_TO"
    printf 'tgk-server-manage: interrupted during the update; starting tgk-server %s again.\n' "$version" >&2
    if [ "$UPDATE_PHASE" != switched ]; then
      switch_to "$UPDATE_FROM" || true
      write_units || true
      systemctl daemon-reload || true
    fi
    systemctl reset-failed tgk-server 2> /dev/null || true
    systemctl start tgk-server || true
    UPDATE_PHASE=""
    UPDATE_RESULT="interrupted; started $version again"
    [ "$status" -eq 0 ] && status=1
  fi
  if [ -n "$UPDATE_RESULT" ]; then
    [ "$status" -ne 0 ] && UPDATE_RESULT="failed: $UPDATE_RESULT"
    record_update "$UPDATE_RESULT"
  elif [ "$status" -ne 0 ]; then
    record_update "failed: ${LAST_ERROR:-exit status $status} (journalctl -u tgk-server-update)"
  fi
}

cmd_update() {
  local force=0 auto=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --force) force=1 ;;
      --auto) auto=1 ;; # the timer's run: does nothing while TGK_AUTO_UPDATE is not 1
      *) die "unknown option '$1' for update." ;;
    esac
    shift
  done
  need_root
  load_config
  [ -f "$PREFIX/VERSION" ] || die "tgk-server is not installed here; run: tgk-server-manage install"
  if [ "$auto" = 1 ] && [ "$TGK_AUTO_UPDATE" != 1 ]; then
    log "Automatic updates are off (TGK_AUTO_UPDATE in $CONFIG): not checking. tgk-server-manage update updates by hand."
    return 0
  fi
  take_lock
  trap update_exit EXIT
  trap 'exit 129' HUP
  trap 'exit 130' INT
  trap 'exit 143' TERM

  local current target
  current=$(installed_version)
  target=$(latest_version) || die "could not read the newest server version from $RELEASES/download/server/."
  if ! is_newer "$target" "$current" && [ "$force" -eq 0 ]; then
    UPDATE_RESULT="up to date ($current)"
    log "tgk-server $current is up to date."
    return 0
  fi
  if [ "$(major "$target")" != "$(major "$current")" ] && [ "$force" -eq 0 ]; then
    UPDATE_RESULT="$target is a new major version: waiting for tgk-server-manage update --force"
    log "tgk-server $target is out, a new major version: not installed automatically. Read its release notes, then run: tgk-server-manage update --force"
    return 0
  fi
  if [ "$force" -eq 0 ] && [ "$(cat "$PREFIX/FAILED" 2>/dev/null || true)" = "$target" ]; then
    UPDATE_RESULT="skipped $target (failed here before)"
    log "tgk-server $target failed to start here before and was rolled back; skipping it. Fix, then: tgk-server-manage update --force"
    return 0
  fi

  log "Updating tgk-server $current -> $target"
  download_release "$target"
  check_snapshot_space
  UPDATE_FROM="$current"
  UPDATE_TO="$target"
  UPDATE_PHASE=stopped
  systemctl stop tgk-server
  if ! snapshot "before-$target"; then
    # Nothing has changed yet: the old version goes on.
    systemctl start tgk-server || true
    UPDATE_PHASE=""
    wait_healthy "$current" || log "tgk-server $current did not answer at $(health_url) after the aborted update; see: journalctl -u tgk-server" >&2
    die "could not snapshot the database into $BACKUPS/updates (disk full?); update to $target aborted, $current is running again."
  fi
  local snap="$SNAP"
  switch_to "$target"
  UPDATE_PHASE=switched
  units_of "$target" || log "Could not write the systemd units of $target; keeping the current ones." >&2
  systemctl start tgk-server || true
  if wait_healthy "$target"; then
    UPDATE_PHASE=""
    if [ "$target" != "$current" ]; then # a reinstall (update --force) keeps the way back to the version before it
      echo "$current" > "$PREFIX/PREVIOUS"
      echo "$snap" > "$PREFIX/PREVIOUS_SNAPSHOT"
    fi
    rm -f "$PREFIX/FAILED"
    install -m 0755 "$PREFIX/releases/$target/tgk-server-manage" "$SELF.new" && mv -f "$SELF.new" "$SELF"
    prune
    UPDATE_RESULT="installed $target (was $current)"
    log "tgk-server $target is running (database snapshot from before the update: $snap)."
    return 0
  fi

  log "tgk-server $target did not answer at $(health_url) within ${TGK_HEALTH_TIMEOUT}s; rolling back to $current." >&2
  journalctl -u tgk-server -n 30 --no-pager >&2 || true
  UPDATE_PHASE=rollback
  systemctl stop tgk-server || true
  local restored=1
  restore_snapshot "$snap" || restored=0
  switch_to "$current"
  write_units
  systemctl daemon-reload
  echo "$target" > "$PREFIX/FAILED"
  systemctl reset-failed tgk-server 2> /dev/null || true # the failed restarts must not hit the start limit
  systemctl start tgk-server || true
  UPDATE_PHASE=""
  [ "$restored" -eq 1 ] || die "update to $target failed, and the database snapshot $snap could not be restored; $current was started on the database as $target left it. Restore the snapshot by hand (docs/SERVER.md, Backup)."
  wait_healthy "$current" || die "update to $target failed and the rollback to $current did not start either; see: journalctl -u tgk-server"
  UPDATE_RESULT="$target did not answer within ${TGK_HEALTH_TIMEOUT}s; rolled back to $current ($target is skipped)"
  die "update to $target failed and was rolled back; $current is running again."
}

# Goes back to PREVIOUS with the snapshot taken before the update to the current version. The current database is
# snapshotted first, so a rollback can itself be rolled back (and the version left is skipped by the daily update).
cmd_rollback() {
  local yes=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --yes | -y) yes=1 ;;
      *) die "unknown option '$1' for rollback." ;;
    esac
    shift
  done
  need_root
  load_config
  [ -f "$PREFIX/VERSION" ] || die "tgk-server is not installed here."
  take_lock
  local current previous snap
  current=$(installed_version)
  previous=$(cat "$PREFIX/PREVIOUS" 2>/dev/null || true)
  snap=$(cat "$PREFIX/PREVIOUS_SNAPSHOT" 2>/dev/null || true)
  [ -n "$previous" ] && [ "$previous" != "$current" ] || die "there is no previous version to go back to."
  [ -x "$PREFIX/releases/$previous/tgk-server" ] || die "tgk-server $previous is no longer in $PREFIX/releases."
  [ -n "$snap" ] && [ -f "$snap/.complete" ] || die "the database snapshot from before the update to $current is missing ($snap)."
  if [ "$yes" -eq 0 ]; then
    log "This switches tgk-server $current back to $previous and puts back the database as it was before the update"
    log "($snap). Changes synced since then are lost (the current database is kept in $BACKUPS/updates)."
    local answer=""
    [ -t 0 ] || die "no terminal to confirm on; run it with --yes."
    read -r -p "Continue? [y/N] " answer
    [[ "$answer" =~ ^[Yy] ]] || { log "Nothing changed."; return 0; }
  fi

  trap update_exit EXIT
  trap 'exit 129' HUP
  trap 'exit 130' INT
  trap 'exit 143' TERM
  check_snapshot_space
  UPDATE_FROM="$current"
  UPDATE_TO="$previous"
  UPDATE_PHASE=stopped
  systemctl stop tgk-server
  if ! snapshot "before-rollback-from-$current"; then
    systemctl start tgk-server || true
    UPDATE_PHASE=""
    die "could not snapshot the current database into $BACKUPS/updates (disk full?); nothing was changed, $current is running again."
  fi
  local saved="$SNAP"
  UPDATE_PHASE=rollback
  restore_snapshot "$snap" || die "could not restore $snap; nothing was changed, $current is starting again."
  switch_to "$previous"
  UPDATE_PHASE=switched
  echo "$current" > "$PREFIX/PREVIOUS"
  echo "$saved" > "$PREFIX/PREVIOUS_SNAPSHOT"
  echo "$current" > "$PREFIX/FAILED" # the daily update must not bring it straight back
  systemctl reset-failed tgk-server 2> /dev/null || true
  systemctl start tgk-server || true
  UPDATE_PHASE=""
  if ! wait_healthy "$previous"; then
    UPDATE_RESULT="rolled back to $previous, which does not answer"
    die "tgk-server $previous did not answer at $(health_url); see: journalctl -u tgk-server. To go forward again: tgk-server-manage rollback"
  fi
  UPDATE_RESULT="rolled back from $current to $previous by hand"
  log "tgk-server $previous is running with the database from before the update to $current."
  log "The database as $current left it: $saved. $current is skipped by the daily update; tgk-server-manage update --force installs it again."
}

# daily/ is written by the service user (the online backup runs as it), updates/ by root; the parent only lets the
# service user through.
backup_dirs() {
  mkdir -p "$BACKUPS/daily" "$BACKUPS/updates"
  chown "root:$SERVICE_USER" "$BACKUPS"
  chmod 750 "$BACKUPS"
  chown "$SERVICE_USER:" "$BACKUPS/daily"
  chmod 700 "$BACKUPS/daily" "$BACKUPS/updates"
}

cmd_backup() {
  need_root
  load_config
  [ -f "$TGK_DB" ] || { log "No database yet ($TGK_DB): nothing to back up."; return 0; }
  take_lock
  backup_dirs
  local file
  file="$BACKUPS/daily/tgk-$(date +%Y-%m-%d).db"
  as_service "$PREFIX/current/tgk-server" backup "$file"
  { ls -1t "$BACKUPS"/daily/tgk-*.db 2>/dev/null || true; } | tail -n +$((TGK_KEEP_BACKUPS + 1)) \
    | while read -r old; do rm -f "$old"; done
}

# Admin commands through the tgk-server wrapper: as the service user, on the configured database.
cmd_admin() {
  [ "$(id -u)" -eq 0 ] || { echo "tgk-server: run as root (sudo)." >&2; exit 1; }
  load_config
  exec runuser -u "$SERVICE_USER" -- env DOTNET_BUNDLE_EXTRACT_BASE_DIR="$DATA/.bundle" TGK_DB="$TGK_DB" \
    "$PREFIX/current/tgk-server" "$@"
}

write_units() {
  cat > "$UNITS/tgk-server.service" <<EOF
# Installed by tgk-server-manage; settings: $CONFIG
[Unit]
Description=TGK sync server
After=network-online.target
Wants=network-online.target

[Service]
User=$SERVICE_USER
EnvironmentFile=$CONFIG
Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=$DATA/.bundle
ExecStart=$PREFIX/current/tgk-server serve --trust-proxy \$TGK_EXTRA_ARGS
Restart=on-failure
RestartSec=5
StateDirectory=tgk
StateDirectoryMode=0700
WorkingDirectory=$DATA
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
EOF
  cat > "$UNITS/tgk-server-backup.service" <<EOF
[Unit]
Description=Back up the TGK sync server's database

[Service]
Type=oneshot
ExecStart=$SELF backup
EOF
  cat > "$UNITS/tgk-server-backup.timer" <<EOF
[Unit]
Description=Daily backup of the TGK sync server

[Timer]
OnCalendar=*-*-* 03:00
RandomizedDelaySec=30min
Persistent=true

[Install]
WantedBy=timers.target
EOF
  cat > "$UNITS/tgk-server-update.service" <<EOF
[Unit]
Description=Update the TGK sync server to its newest release
After=network-online.target tgk-server-backup.service
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=$SELF update --auto
EOF
  cat > "$UNITS/tgk-server-update.timer" <<EOF
[Unit]
Description=Daily update check of the TGK sync server

[Timer]
OnCalendar=*-*-* 04:00
RandomizedDelaySec=1h
Persistent=true

[Install]
WantedBy=timers.target
EOF
  # Admin commands as the service user, on the right database: tgk-server users, tgk-server user create <name>, ...
  cat > "$WRAPPER" <<EOF
#!/bin/sh
# Installed by tgk-server-manage: runs tgk-server admin commands as $SERVICE_USER on the server's database ($CONFIG).
exec $SELF admin "\$@"
EOF
  chmod 0755 "$WRAPPER"
}

cmd_write_units() {
  need_root
  load_config
  write_units
  systemctl daemon-reload
}

cmd_install() {
  local listen="" proxies="" auto=1 keep="" open_registration=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --listen) listen="${2:?--listen needs host:port}"; shift ;;
      --known-proxy) proxies="${proxies:+$proxies,}${2:?--known-proxy needs an address or network}"; shift ;;
      --no-auto-update) auto=0 ;;
      --keep-backups) keep="${2:?--keep-backups needs a number}"; shift ;;
      --open-registration) open_registration=1 ;;
      -h | --help) sed -n '2,15p' "$0"; return 0 ;;
      *) die "unknown option '$1' for install." ;;
    esac
    shift
  done
  [ -z "$keep" ] || [[ "$keep" =~ ^[1-9][0-9]*$ ]] || die "--keep-backups needs a number."
  need_root
  [ -d /run/systemd/system ] || die "systemd is not running here; tgk-server-manage needs it (for an LXC: a systemd-based template such as Debian or Ubuntu)."
  if ldd --version 2>&1 | grep -i musl > /dev/null; then
    die "this system uses musl (e.g. Alpine); tgk-server needs glibc: use a Debian, Ubuntu, Fedora or similar container."
  fi
  rid > /dev/null
  for tool in curl sha256sum flock runuser; do
    command -v "$tool" > /dev/null && continue
    if [ "$tool" = curl ] && command -v apt-get > /dev/null; then
      apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq curl ca-certificates > /dev/null
    elif [ "$tool" = curl ] && command -v dnf > /dev/null; then
      dnf install -y -q curl
    else
      die "'$tool' is missing; install it and run this again."
    fi
  done
  take_lock

  id "$SERVICE_USER" > /dev/null 2>&1 || useradd --system --no-create-home --home-dir "$DATA" --shell /usr/sbin/nologin "$SERVICE_USER"
  mkdir -p "$PREFIX/releases" "$DATA" "$CONFIG_DIR"
  chown "$SERVICE_USER:" "$DATA"
  chmod 700 "$DATA"
  backup_dirs

  if [ ! -f "$CONFIG" ]; then
    cat > "$CONFIG" <<EOF
# tgk-server settings (docs/SERVER.md). After a change: systemctl restart tgk-server
# KEY=value lines (read by systemd and by tgk-server-manage; nothing here is run as a script).
# Where it listens. Behind a reverse proxy on another machine (HAProxy, nginx, Caddy): 0.0.0.0, plus TGK_KNOWN_PROXIES.
TGK_URLS=http://127.0.0.1:5080
TGK_DB=$DATA/tgk.db
# Reverse proxies on other machines whose X-Forwarded-For/Proto are trusted (addresses or networks, comma-separated).
TGK_KNOWN_PROXIES=
# More options for "tgk-server serve", e.g. --rate-limit 40
TGK_EXTRA_ARGS=
# Daily database backups kept in $BACKUPS/daily
TGK_KEEP_BACKUPS=14
# 1: install new server releases by themselves every night (same MAJOR version only); 0: only with "tgk-server-manage update"
TGK_AUTO_UPDATE=1
# Seconds an updated server has to answer before the update is rolled back
TGK_HEALTH_TIMEOUT=120
EOF
    chmod 640 "$CONFIG"
    chgrp "$SERVICE_USER" "$CONFIG"
    [ -n "$proxies" ] && [ -z "$listen" ] && listen="0.0.0.0:5080"
  fi
  [ -n "$listen" ] && set_config TGK_URLS "http://$listen"
  [ -n "$proxies" ] && set_config TGK_KNOWN_PROXIES "$proxies"
  [ -n "$keep" ] && set_config TGK_KEEP_BACKUPS "$keep"
  set_config TGK_AUTO_UPDATE "$auto"
  load_config

  local version
  version=$(installed_version)
  if [ -z "$version" ] || [ ! -x "$PREFIX/current/tgk-server" ]; then
    version=$(latest_version) || die "could not read the newest server version from $RELEASES/download/server/."
    log "Installing tgk-server $version ($(rid))"
    download_release "$version"
    switch_to "$version"
  else
    log "tgk-server $version is already installed; updating the configuration and services."
  fi
  install -m 0755 "$PREFIX/releases/$version/tgk-server-manage" "$SELF.new" && mv -f "$SELF.new" "$SELF"
  write_units

  local new_db=0
  [ -f "$TGK_DB" ] || new_db=1
  if [ "$new_db" -eq 1 ] && [ "$open_registration" -eq 0 ]; then
    # Reachable through a subdomain: nobody signs up uninvited. Accounts are made with "tgk-server user create".
    as_service "$PREFIX/current/tgk-server" registration off > /dev/null
  fi

  systemctl daemon-reload
  systemctl enable --now tgk-server-backup.timer > /dev/null
  if [ "$TGK_AUTO_UPDATE" = 1 ]; then
    systemctl enable --now tgk-server-update.timer > /dev/null
  else
    systemctl disable --now tgk-server-update.timer > /dev/null 2>&1 || true
  fi
  systemctl enable tgk-server > /dev/null
  systemctl restart tgk-server || true
  if ! wait_healthy "$version" && [ "$(systemctl show -p ExecMainStatus --value tgk-server)" = 226 ]; then
    # 226/NAMESPACE: the container can't set up the service's sandbox (an unprivileged LXC without "nesting").
    log "This container does not allow the service's sandbox (status 226/NAMESPACE); running tgk-server without it."
    log "To keep it: turn on 'nesting' for the container (Proxmox: Options -> Features), then delete $UNITS/tgk-server.service.d/container.conf"
    mkdir -p "$UNITS/tgk-server.service.d"
    printf '[Service]\nProtectSystem=false\nProtectHome=false\nPrivateTmp=false\n' > "$UNITS/tgk-server.service.d/container.conf"
    systemctl daemon-reload
    systemctl reset-failed tgk-server 2> /dev/null || true
    systemctl restart tgk-server || true
  fi
  if ! wait_healthy "$version"; then
    systemctl status tgk-server --no-pager -l >&2 || true
    journalctl -u tgk-server -n 40 --no-pager >&2 || true
    die "tgk-server did not answer at $(health_url) (its log is above)."
  fi

  log ""
  log "tgk-server $version is running on ${TGK_URLS} (database $TGK_DB)."
  [ -n "${TGK_KNOWN_PROXIES:-}" ] && log "Forwarded headers are trusted from: $TGK_KNOWN_PROXIES"
  log "Backups: daily in $BACKUPS/daily (last $TGK_KEEP_BACKUPS kept)."
  if [ "$TGK_AUTO_UPDATE" = 1 ]; then
    log "Updates: installed by themselves every night from the server releases (tgk-server-manage status)."
  else
    log "Updates: by hand, with: tgk-server-manage update"
  fi
  if [ "$new_db" -eq 1 ]; then
    log ""
    if [ "$open_registration" -eq 0 ]; then
      log "Self-registration is off. Invite each user, then they choose \"Create an account\" in the app:"
    else
      log "Self-registration is on. To invite users instead: tgk-server registration off, then:"
    fi
    log "    tgk-server user create <name>"
  fi
}

cmd_status() {
  load_config
  local previous
  previous=$(cat "$PREFIX/PREVIOUS" 2>/dev/null || true)
  log "Installed:   $(installed_version)"
  log "Latest:      $(latest_version 2>/dev/null || echo '(could not check)')"
  [ -n "$previous" ] && log "Previous:    $previous (tgk-server-manage rollback)"
  [ -f "$PREFIX/FAILED" ] && log "Skipped:     $(cat "$PREFIX/FAILED") (failed or rolled back; update --force installs it)"
  log "Last update: $(cat "$PREFIX/LAST_UPDATE" 2>/dev/null || echo '(none yet)')"
  log "Listening:   $TGK_URLS"
  log "Proxies:     ${TGK_KNOWN_PROXIES:-loopback only}"
  log "Service:     $(systemctl is-active tgk-server 2>/dev/null || true)"
  log "Auto-update: $([ "$TGK_AUTO_UPDATE" = 1 ] && echo on || echo off)"
  log "Last backup: $(ls -1t "$BACKUPS"/daily/tgk-*.db 2>/dev/null | head -n 1 || true)"
  log ""
  systemctl list-timers 'tgk-server-*' --no-pager 2>/dev/null || true
}

cmd_uninstall() {
  need_root
  take_lock
  systemctl disable --now tgk-server tgk-server-update.timer tgk-server-backup.timer > /dev/null 2>&1 || true
  rm -rf "$UNITS"/tgk-server.service "$UNITS"/tgk-server.service.d "$UNITS"/tgk-server-backup.{service,timer} "$UNITS"/tgk-server-update.{service,timer}
  systemctl daemon-reload
  rm -rf "$PREFIX" "$WRAPPER"
  log "Removed tgk-server. Kept: the database ($DATA), the backups ($BACKUPS) and the settings ($CONFIG)."
  rm -f "$SELF"
}

main() {
  local command="${1:-}"
  [ $# -gt 0 ] && shift
  case "$command" in
    install) cmd_install "$@" ;;
    update) cmd_update "$@" ;;
    rollback) cmd_rollback "$@" ;;
    backup) cmd_backup "$@" ;;
    status) cmd_status "$@" ;;
    uninstall) cmd_uninstall "$@" ;;
    admin) cmd_admin "$@" ;;             # used by the tgk-server wrapper
    write-units) cmd_write_units "$@" ;; # used by an update, with the new release's copy of this script
    *) sed -n '2,15p' "$0"; [ -z "$command" ] || [ "$command" = help ] || [ "$command" = --help ] || exit 2 ;;
  esac
}

# Sourcing the file (tests) only defines the functions.
if [ "${BASH_SOURCE[0]:-$0}" = "$0" ]; then main "$@"; fi
