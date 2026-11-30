#!/usr/bin/env bash
# End-to-end test of packaging/server/tgk-server-manage.sh on a disposable Linux machine with systemd (CI runs it on
# a GitHub runner): install, admin commands, settings with spaces, backup, updates, a broken update that is rolled
# back and skipped, aborted snapshots that leave the old server running, a rollback by hand, a skipped major update and
# a tampered download. It publishes tgk-server under made-up versions and serves them over HTTPS as fake server
# releases (download/server-vX.Y.Z/ and the download/server/ pointer). Needs root (sudo), the .NET SDK, python3 and
# openssl. Never run it on a machine whose tgk-server you care about: it installs and uninstalls one.
set -euo pipefail
cd "$(dirname "$0")/.."

[ "$(id -u)" -eq 0 ] || { echo "run as root" >&2; exit 1; }
rid=linux-x64
work=$(mktemp -d)
releases="$work/releases"
port=8765
manage=/usr/local/sbin/tgk-server-manage
# A broken version should not keep the test waiting for two minutes.
export TGK_HEALTH_TIMEOUT=20

fail() { echo "FAIL: $*" >&2; journalctl -u tgk-server -n 40 --no-pager >&2 || true; exit 1; }
step() { echo; echo "==== $*"; }
# Checks that stdin contains $1, reading all of it (grep -q would stop early and fail the pipe under pipefail).
has() {
  local input
  input=$(cat)
  printf '%s\n' "$input"
  [[ "$input" == *"$1"* ]]
}
trap 'echo "FAIL: line $LINENO: $BASH_COMMAND" >&2; journalctl -u tgk-server -u tgk-server-backup -u tgk-server-update -n 40 --no-pager >&2 || true' ERR

publish() { # version
  dotnet publish src/TGK.Server -c Release -r "$rid" --self-contained -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none \
    -p:Version="$1" -o "$work/publish-$1" -v q -nologo > /dev/null
  release "$1" "$work/publish-$1/tgk-server"
}

# The files of a server release, as CI publishes them (docs/RELEASING.md, "Server releases").
release() { # version executable
  local dir="$releases/download/server-v$1"
  mkdir -p "$dir"
  cp "$2" "$dir/tgk-server-$rid"
  cp packaging/server/tgk-server-manage.sh "$dir/"
  echo "$1" > "$dir/tgk-server.version"
  (cd "$dir" && sha256sum "tgk-server-$rid" tgk-server-manage.sh tgk-server.version > tgk-server-SHA256SUMS)
}

# The rolling "server" pointer release: the newest version's tgk-server.version and tgk-server-manage.sh.
make_latest() { # version
  ln -sfn "server-v$1" "$releases/download/server"
}

info() { curl -fsS http://127.0.0.1:5080/api/info; }
main_pid() { systemctl show -p MainPID --value tgk-server; }

cleanup() {
  umount /var/backups/tgk/updates 2> /dev/null || true
  "$manage" uninstall > /dev/null 2>&1 || true
  rm -rf /var/lib/tgk /var/backups/tgk /etc/tgk
  userdel tgk 2> /dev/null || true
  kill "$server" 2> /dev/null || true
  rm -rf "$work"
}

step "Fake releases 0.0.1, 0.0.2, a broken 0.0.3, 0.0.4 and 1.0.0"
publish 0.0.1
publish 0.0.2
publish 0.0.4
publish 1.0.0
printf '#!/bin/sh\nif [ "$1" = --version ]; then echo 0.0.3; exit 0; fi\necho "broken on purpose" >&2\nexit 3\n' > "$work/broken"
chmod +x "$work/broken"
release 0.0.3 "$work/broken"
make_latest 0.0.1
# HTTPS with a certificate of our own: tgk-server-manage downloads over https only.
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1 \
  -keyout "$work/key.pem" -out "$work/cert.pem" 2> /dev/null
export CURL_CA_BUNDLE="$work/cert.pem"
(cd "$releases" && exec python3 -c '
import http.server, ssl, sys
ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.load_cert_chain(sys.argv[2], sys.argv[3])
httpd = http.server.ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), http.server.SimpleHTTPRequestHandler)
httpd.socket = ctx.wrap_socket(httpd.socket, server_side=True)
httpd.serve_forever()
' "$port" "$work/cert.pem" "$work/key.pem" > /dev/null 2>&1) &
server=$!
trap cleanup EXIT
sleep 1
export TGK_RELEASE_BASE="https://127.0.0.1:$port"

step "Install (the installer from the pointer release, as in docs/SERVER.md)"
curl -fsS -o "$work/tgk-server-manage.sh" "$TGK_RELEASE_BASE/download/server/tgk-server-manage.sh"
bash "$work/tgk-server-manage.sh" install --known-proxy 10.1.2.3 --keep-backups 3
[ "$(cat /opt/tgk/VERSION)" = 0.0.1 ] || fail "VERSION is not 0.0.1"
info | has '"version":"0.0.1"' || fail "0.0.1 is not answering"
info | has '"registrationOpen":false' || fail "registration should be off on a new install"
grep -q '^TGK_URLS=http://0.0.0.0:5080$' /etc/tgk/server.env || fail "a known proxy should make it listen on 0.0.0.0"
journalctl -u tgk-server --no-pager | has "trusted from loopback and 10.1.2.3" || fail "the proxy is not trusted"
systemctl is-enabled tgk-server-update.timer tgk-server-backup.timer > /dev/null || fail "timers are not enabled"
[ "$(stat -c %U:%a /var/lib/tgk/tgk.db)" = tgk:600 ] || fail "the database should be tgk's, mode 600"
if bash "$work/tgk-server-manage.sh" install --listen '127.0.0.1:5080"x' 2> /dev/null; then fail "a quote in a setting should be refused"; fi

step "A setting with spaces (server.env is read by systemd and by tgk-server-manage alike)"
sed -i 's/^TGK_EXTRA_ARGS=.*/TGK_EXTRA_ARGS=--rate-limit 40/' /etc/tgk/server.env
systemctl restart tgk-server
for _ in $(seq 1 20); do info > /dev/null 2>&1 && break; sleep 1; done
tr '\0' ' ' < "/proc/$(main_pid)/cmdline" | has "--rate-limit 40" || fail "TGK_EXTRA_ARGS did not reach tgk-server"

step "Admin commands through the wrapper"
tgk-server user create alice | has "Invited 'alice'" || fail "user create"
tgk-server users | has alice || fail "users"

step "Backup"
systemctl start tgk-server-backup.service
ls /var/backups/tgk/daily/tgk-*.db > /dev/null || fail "no daily backup"
[ "$(stat -c %U:%a /var/backups/tgk/daily/tgk-"$(date +%Y-%m-%d)".db)" = tgk:600 ] || fail "the backup should be tgk's, mode 600"

step "Up to date"
"$manage" update --auto | has "up to date" || fail "0.0.1 should be up to date"

step "Update to 0.0.2"
make_latest 0.0.2
"$manage" update --auto
[ "$(cat /opt/tgk/VERSION)" = 0.0.2 ] || fail "VERSION is not 0.0.2"
info | has '"version":"0.0.2"' || fail "0.0.2 is not answering"
tgk-server users | has alice || fail "the data did not survive the update"
ls -d /var/backups/tgk/updates/*-before-0.0.2 > /dev/null || fail "no snapshot before the update"
[ "$(cat /opt/tgk/PREVIOUS)" = 0.0.1 ] || fail "PREVIOUS should be 0.0.1"
"$manage" status | has "installed 0.0.2 (was 0.0.1)" || fail "status should show the last update"
tr '\0' ' ' < "/proc/$(main_pid)/cmdline" | has "--rate-limit 40" || fail "TGK_EXTRA_ARGS was lost by the update"

step "A broken 0.0.3 is rolled back and then skipped"
make_latest 0.0.3
if "$manage" update --auto; then fail "the broken update should fail"; fi
[ "$(cat /opt/tgk/VERSION)" = 0.0.2 ] || fail "not rolled back to 0.0.2"
info | has '"version":"0.0.2"' || fail "0.0.2 is not answering after the rollback"
tgk-server users | has alice || fail "the data did not survive the rollback"
[ "$(cat /opt/tgk/FAILED)" = 0.0.3 ] || fail "0.0.3 should be marked as failed"
"$manage" update --auto | has "skipping it" || fail "the failed version should be skipped"
"$manage" update | has "skipping it" || fail "a plain update should skip the failed version too"
"$manage" status | has "Skipped:     0.0.3" || fail "status should show the skipped version"

step "A snapshot that can't be written aborts the update; 0.0.2 goes on"
make_latest 0.0.4
mv /var/backups/tgk/updates "$work/updates"
echo "not a directory" > /var/backups/tgk/updates
if "$manage" update; then fail "an update without its snapshot should fail"; fi
[ "$(cat /opt/tgk/VERSION)" = 0.0.2 ] || fail "0.0.4 was installed without a snapshot"
systemctl is-active tgk-server > /dev/null || fail "the server is down after the aborted update"
info | has '"version":"0.0.2"' || fail "0.0.2 is not answering after the aborted update"
[ "$(cat /opt/tgk/FAILED)" = 0.0.3 ] || fail "an aborted update should not mark 0.0.4 as failed"
"$manage" status | has "could not snapshot" || fail "status should show why the update failed"
rm -f /var/backups/tgk/updates
mv "$work/updates" /var/backups/tgk/updates

step "Too little space for a snapshot: refused before the server is stopped"
if mount -t tmpfs -o size=1m tmpfs /var/backups/tgk/updates 2> /dev/null; then
  pid=$(main_pid)
  if "$manage" update; then fail "an update without space for its snapshot should fail"; fi
  [ "$(main_pid)" = "$pid" ] || fail "the server was restarted although the update was refused"
  [ "$(cat /opt/tgk/VERSION)" = 0.0.2 ] || fail "0.0.4 was installed without space for a snapshot"
  umount /var/backups/tgk/updates
else
  echo "(skipped: tmpfs can't be mounted here)"
fi

step "Update to 0.0.4, then roll back by hand"
"$manage" update
info | has '"version":"0.0.4"' || fail "0.0.4 is not answering"
tgk-server user create bob | has "Invited 'bob'" || fail "user create bob"
if "$manage" rollback < /dev/null; then fail "rollback without a terminal or --yes should refuse"; fi
"$manage" rollback --yes
[ "$(cat /opt/tgk/VERSION)" = 0.0.2 ] || fail "rollback did not switch to 0.0.2"
info | has '"version":"0.0.2"' || fail "0.0.2 is not answering after the rollback"
tgk-server users | has alice || fail "alice is missing after the rollback"
if tgk-server users | has bob > /dev/null; then fail "the rollback should restore the database from before 0.0.4"; fi
[ "$(cat /opt/tgk/FAILED)" = 0.0.4 ] || fail "a version rolled back by hand should be skipped"
"$manage" update --auto | has "skipping it" || fail "the rolled back version should be skipped"
ls -d /var/backups/tgk/updates/*-before-rollback-from-0.0.4 > /dev/null || fail "no snapshot before the rollback"

step "A new major version waits for a manual update"
make_latest 1.0.0
"$manage" update --auto | has "new major version" || fail "1.0.0 should not install by itself"
[ "$(cat /opt/tgk/VERSION)" = 0.0.2 ] || fail "1.0.0 was installed"
"$manage" update --force
info | has '"version":"1.0.0"' || fail "1.0.0 is not answering after update --force"
[ ! -f /opt/tgk/FAILED ] || fail "a successful update should clear FAILED"
[ "$(ls /opt/tgk/releases | wc -l)" -le 3 ] || fail "more than 3 releases kept: $(ls /opt/tgk/releases)"

step "A tampered download is refused"
release 1.0.1 "$work/publish-1.0.0/tgk-server"
echo garbage >> "$releases/download/server-v1.0.1/tgk-server-$rid"
make_latest 1.0.1
if "$manage" update --auto; then fail "a file that fails its checksum should be refused"; fi
[ "$(cat /opt/tgk/VERSION)" = 1.0.0 ] || fail "the tampered version was installed"
info | has '"version":"1.0.0"' || fail "1.0.0 stopped answering"

step "Status"
"$manage" status

echo
echo "tgk-server-manage: all checks passed"
