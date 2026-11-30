# tgk-server changelog

Changes to the sync server (`src/TGK.Server`) and its installer `tgk-server-manage`, newest first. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/).
The server has its own release line, `server-vX.Y.Z` (see [RELEASING.md](RELEASING.md), "Server releases"); the
client's changes are in [CHANGELOG.md](../CHANGELOG.md).

Add every change to the server or to `tgk-server-manage` under **Unreleased** in the same pull request as the change.
A server release renames that section to the version and dates it; its text becomes the release notes. A MAJOR
version is not installed by itself on running servers: say in its notes what the admin has to do.

## [Unreleased]

The first release of the server on its own release line. Until now it was built from source (it is part of the
repository since TGK 0.1.0) or taken from the client's nightly builds.

### Added

- **Sync server for TGK**: one self-contained executable with one SQLite file, for Linux x64 and ARM64
  (`tgk-server-linux-x64`, `tgk-server-linux-arm64`; no .NET, no ICU needed). Accounts with sign-in by password plus an
  authenticator app (TOTP), signed-in devices that users can sign out, password change, and sync of the end-to-end
  encrypted vault (the server stores only ciphertext). Each account holds at most 50,000 items and 64 MB.
- **Admin commands** on the database, also while the server runs: `users`, `user create <name>` (an invite code for
  "Create an account", which also works with registration closed), `user show|disable|enable|delete|reset-totp|
  revoke-sessions <name>`, `registration on|off|status`, `backup <file>` (a consistent copy while the server runs)
  and `--version`.
- **`--known-proxy <ip|cidr>`** (or `TGK_KNOWN_PROXIES`): trusts `X-Forwarded-For`/`-Proto` from a reverse proxy on
  another machine (e.g. HAProxy ending TLS for a subdomain), so client addresses and rate limits are right behind it.
- **`tgk-server-manage`**, which installs the server on any systemd Linux (a Proxmox LXC too) and looks after it: a new
  install has self-registration off; every night it backs up the database and installs a newer server release of the
  same MAJOR version (checked against SHA-256 sums; the database is snapshotted first, and a version that does not
  answer within `TGK_HEALTH_TIMEOUT` seconds, 120 by default, is rolled back and skipped). `tgk-server-manage
  rollback` goes back to the previous version with its snapshot; `status` shows the last update's result. Install:
  `https://github.com/AlexandruMindra/TGK/releases/download/server/tgk-server-manage.sh` (docs/SERVER.md).

### Changed

- The server has its own version (`/api/info` and `tgk-server --version` report it in full, e.g. `1.0.0`) and its
  own releases, `server-vX.Y.Z`; installed servers follow those instead of the client's releases.

### Fixed

- Starting under systemd (or from `/`) no longer watches the whole file system for settings files before listening,
  which took minutes and hundreds of MB of memory.
- `tgk-server-manage` (compared with the nightly builds' copy): settings with spaces in `/etc/tgk/server.env` (e.g.
  `TGK_EXTRA_ARGS=--rate-limit 40`) no longer break updates, backups and the `tgk-server` admin wrapper; an update
  whose database snapshot cannot be written (disk full) is aborted with the old server still running, and the free
  space is checked before the server is stopped; the server is started again if the update is interrupted; the
  health check compares the full version; unit changes ship with updates; a plain `update` skips a failed version too;
  `install` waits for a running update; downloads are HTTPS only; one release fewer is kept, as intended (3).

[Unreleased]: https://github.com/AlexandruMindra/TGK/commits/main/src/TGK.Server
