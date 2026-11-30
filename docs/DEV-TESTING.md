# Development testing

All commands run from the repository root with the .NET 10 SDK on `PATH`.

## Unit tests

```bash
scripts/test.sh                           # fastest: builds, then runs all test executables in parallel (~10 s)
scripts/test.sh --no-build -class "*VaultTests"   # xunit filters are passed through
dotnet test TGK.slnx                      # everything; the SSH end-to-end tests are skipped unless configured (below)
dotnet test tests/TGK.Server.Tests --filter FullyQualifiedName~ClientServerE2E   # real client against the in-process server
```

`ClientServerE2ETests` drives the client's `RemoteVaultService` against the server in-process (two devices:
register, sync, delete, revoke, password change) and checks that the SQLite file holds no plaintext.

## Local sync server

For client development against a real server (see [SERVER.md](SERVER.md) for the server itself):

```bash
dotnet build src/TGK.Server
dotnet src/TGK.Server/bin/Debug/net10.0/tgk-server.dll serve --urls http://127.0.0.1:5080 --db /tmp/tgk-dev/tgk.db
```

In the client, use `http://127.0.0.1:5080` as the server URL (plain `http://` is only accepted for loopback hosts)
and "Create an account"; the QR code works with Google Authenticator or any TOTP app, and the setup key can be
copied instead. Useful CLI commands against the same database (they take effect immediately):
`user reset-totp <name>` (the next sign-in shows the authenticator setup step), `user revoke-sessions <name>` (the
client returns to the login screen with a notice on its next sync), `registration off` plus `user create <name>`
(the invite code goes into "Create an account").

"Keep me signed in" stores the session and an encrypted vault cache in the config directory (`XDG_CONFIG_HOME`), so
the next start opens the main window directly; use a throwaway `XDG_CONFIG_HOME` to start clean, or on any platform
`TGK_CONFIG_DIR` (an absolute path; it is the config directory itself, and also holds the agent socket, so a
development build does not meet the installed TGK; on Windows, where .NET ignores an `APPDATA` override, it is the
only way; keep it outside AppData if MSIX clients such as Claude Desktop should reach the agents). `mock://localhost`
still selects the built-in mock vault (any username and password, no authenticator code).

## End-to-end SSH tests

`tests/TGK.Core.Tests/SshEndToEndTests.cs` (trait `Category=E2E`) opens real sessions and renders them through the
terminal emulator. It needs a throwaway SSH server on a loopback port that gives each session a `bash` login shell
in a PTY, honours `pty-req`/`window-change`, and accepts one test user by password and by an authorized key. The jump
host and tunnel tests also need it to allow port forwarding (`direct-tcpip` and `tcpip-forward`; jump tests reach the
server through itself, also as `localhost`), and the environment test passes only when it accepts `env` requests
(it is skipped otherwise).
`scripts/e2e-sshd.py` is such a server (asyncssh; any disposable OpenSSH server in a container or VM works too). It
also offers exec commands and SFTP for the agent tests, and runs everything as the user who starts it, so never expose
it:

```bash
python3 -m venv .venv-ssh && .venv-ssh/bin/pip install asyncssh
ssh-keygen -q -t ed25519 -N "" -f <keydir>/client_key
.venv-ssh/bin/python scripts/e2e-sshd.py --user test --password test --authorized-key <keydir>/client_key.pub   # 127.0.0.1:2222
.venv-ssh/bin/python scripts/e2e-sshd.py --port 2224 --no-sftp     # optional: for the agents' fallback without SFTP
```

Run the tests against it:

```bash
export TGK_E2E_SSH='<user>:<password>@127.0.0.1:2222'
export TGK_E2E_SSH_KEY=<keydir>/client_key                   # optional: enables the private-key test
export TGK_E2E_SSH_LEGACY='<user>:<password>@127.0.0.1:2223'  # optional: a server offering only legacy key exchange
                                                             # (e.g. diffie-hellman-group14-sha1) for the "Legacy algorithms" test
export TGK_E2E_SSH_NOSFTP='test:test@127.0.0.1:2224'         # optional: the server started with --no-sftp
export TGK_E2E_SSH_SUDO='test:test@127.0.0.1:2225'           # optional: a server started by a (non-root) user whose
export TGK_E2E_SUDO_PASSWORD=<that user's sudo password>     # sudo asks for a password, for the sudo prompts
dotnet test tests/TGK.Core.Tests --filter Category=E2E
```

Never point these variables at a real server or account. Besides the terminal sessions (`SshEndToEndTests`) this
runs the file browser's tests (`SftpEndToEndTests`: listing with links, create/rename/delete, links removed without
their targets, permissions, uploads and downloads of folders with conflicts and cancellation, edited files uploaded
back, jump hosts, copies and moves between two hosts through the local buffer and within one host, and the direct
copy from host to host, which needs an `ssh` client at `/usr/bin/ssh` on the test server's machine and, with
`TGK_E2E_SSH_KEY`, also signs in to host B with a key that has a passphrase; the editor's reads and saves, and its sudo
access when the test server's user has passwordless sudo) and the agent tests: `RemoteConnectionEndToEndTests` (commands, SFTP and the fallback through commands; sudo asking for its password with `TGK_E2E_SSH_SUDO`)
and `AgentEndToEndTests`, which starts the real `tgk-mcp` from an MCP client and calls every tool through an
`AgentEndpoint` (approvals, read-only access and hanging up are checked too; the tests that need no SSH server always
run).

## Agents with Claude Code

To try agents against the test server: sign in to the mock vault (`--dev-login`), add a host for
`test:test@127.0.0.1:2222` with Agent access set (or edit `dev-vault-demo.json` in the config directory while TGK is
closed), turn on Settings → Agents, then register the built `tgk-mcp` in a scratch directory:

```bash
claude mcp add --scope local tgk -e TGK_CONFIG_DIR=<TGK's config directory, e.g. /tmp/tgk-xdg/tgk> -e DOTNET_ROOT=$HOME/.dotnet \
  -- "$PWD/src/TGK.Client/bin/Debug/net10.0/tgk-mcp"
claude mcp list        # tgk: ... ✓ Connected
```

Debug builds are framework-dependent, hence `DOTNET_ROOT` when .NET is not installed system-wide; published builds
are self-contained. Scenes for the agent UI: `agents`, `host-editor-agents`, `agent-approval`, `agent-command`,
`agent-activity`.

## GUI checks

The client has developer flags for driving UI states without a mouse (harmless unless passed):

| Flag | Effect |
|---|---|
| `--dev-login` | Sign in to the mock vault as `demo` (never restores a kept session). |
| `--scene=<name>` | Open a UI state. Login screen: `login`, `login-totp` (authenticator reset), `register`, `register-totp` (these never restore a kept session). Signed in, on a kept session if one is restored, else the mock vault: `main`, `split` (a split view: the new-tab page and two sessions), `tabs-overflow` (more tabs than fit in the strip), `update` (the status bar's "new version available" chip), `host-editor` (also `host-editor-connection`, `host-editor-tunnels`, `host-editor-appearance`: the host editor on that tab), `group-settings`, `connection-defaults` (Settings on the synced connection defaults), `identities`, `settings`, `hostkey`, `hostkey-changed`, `password-prompt`, `menu`, `devices`, `change-password`, `local-terminal` (a shell of this computer in a tab), `run-command` (a command ready to run on the first group's hosts). The mock vault's sample hosts include a group-level jump host (Production → bastion), a tunnel (db-primary) and a color scheme (homelab). |
| `--dev-connect=<user>[:<password>]@<host>[:<port>]` | After sign-in, open a session tab to that address (no password: the prompt appears). |
| `--dev-send=<text>` | Typed into the `--dev-connect` session once connected; `\r`, `\n`, `\t`, `\e` and `\\` are unescaped. |
| `--dev-files[=<folder>]` | `--dev-connect` opens a Files tab (SFTP) instead of a terminal, at that remote folder (else home). |
| `--window=<W>x<H>` | Initial window size. |
| `--fps` | Blossom's frame-time overlay. |
| `--system-titlebar` | Keep the system title bar above the tab strip (Windows; Linux and macOS always have it). |

Screenshots on a private X server (never the real display), with a throwaway config directory:

```bash
dotnet build src/TGK.Client
Xvfb :99 -screen 0 1280x800x24 &
cd src/TGK.Client/bin/Debug/net10.0
DISPLAY=:99 LIBGL_ALWAYS_SOFTWARE=1 XDG_CONFIG_HOME=/tmp/tgk-xdg \
  ~/.dotnet/dotnet TGK.dll --dev-connect='<user>:<password>@127.0.0.1:2222' --dev-send='ls --color=always -la\r' &
sleep 6 && DISPLAY=:99 scrot -o /tmp/tgk-session.png
```

The first connection to a host shows the host-key prompt; `DISPLAY=:99 xte 'key Return'` trusts it (the key is then
stored in the mock vault under `XDG_CONFIG_HOME`). The prompt accepts Enter only after the keyboard has been quiet
for a second since it opened, so wait a moment before sending it. Kill the app and Xvfb when done.
