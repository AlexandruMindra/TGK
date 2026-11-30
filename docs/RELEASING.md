# Versioning and releases

## Rules

1. **One version per release line, one place each.** `<Version>` in `Directory.Build.props` is the client's version.
   The sync server has a release line of its own (see [Server releases](#server-releases)): its version is
   `<Version>` in `src/TGK.Server/TGK.Server.csproj`. Each is always the **next** release of its line, never one that
   is already published. The rules below are written for the client; the server's follow them with `server-vX.Y.Z`
   tags and [SERVER-CHANGELOG.md](SERVER-CHANGELOG.md).
2. **Semantic versioning** `MAJOR.MINOR.PATCH`: PATCH for fixes only, MINOR for new features (the default next step),
   MAJOR for breaking changes (e.g. a sync protocol or vault format change that older clients can't read).
3. **A release is a tag `vX.Y.Z` on `main` whose X.Y.Z equals `<Version>`.** CI refuses the release otherwise.
4. **Published releases are immutable.** Never move, delete or re-push a `v*` tag and never replace its files.
   A broken release is fixed by a new PATCH release.
5. **Right after releasing, bump `<Version>`** to the next planned version (usually the next MINOR) and push.
6. **Every user-visible change is written down in [CHANGELOG.md](../CHANGELOG.md)** under `## [Unreleased]`, in the
   same commit or pull request as the change. The release's section becomes its GitHub release notes; CI refuses to
   release a version without one. The nightly's notes show the Unreleased section.
7. **`nightly` is not a release.** Every push to `main` replaces the `nightly` pre-release (tag and files) with that
   commit's build, versioned `X.Y.Z-nightly.N` (X.Y.Z = the upcoming version, N = CI run number). Pull request
   builds are `X.Y.Z-ci.N` and are only kept as run artifacts.
8. **Releases are cut only on the maintainer's word.** A coding agent may prepare a release (the CHANGELOG section,
   the checks above) but creates and pushes the tag `vX.Y.Z` or `server-vX.Y.Z`, and with it the GitHub release, only
   when the maintainer asked for that release or approved it explicitly, for that version. Nightly builds are not
   affected: they follow every push to `main`.
9. **Windows builds are signed (Authenticode) once signing is set up**, so Windows shows the publisher and SmartScreen
   does not stop the installer as an unknown app. CI signs on pushes to `main` and on `v*` tags (see
   [Code signing](#code-signing)); never ship a release whose Windows files were signed and then changed, and never
   disable or bypass the signature check in CI to get a build out.

Every binary also records its commit (`X.Y.Z+<sha>` in the informational version).

## Self-update contract

Clients look for updates on GitHub and install them in place ("Update now" in the status bar), so every release (and
the nightly) must keep publishing:

- `TGK-linux-x64.tar.gz` and `TGK-win-x64.zip`, each holding one top-level `TGK/` folder with the self-contained
  publish output (the executable `TGK` / `TGK.exe` and `TGK.dll` among it, and `tgk-mcp` / `tgk-mcp.exe`, the MCP
  server agents run from that folder: users register its path, so it must stay next to `TGK`). The Windows installer installs the same
  folder (per user, so it stays writable) and those installs update from the zip;
- `TGK-osx-arm64.tar.gz` and `TGK-osx-x64.tar.gz`, each holding one top-level `TGK.app/` bundle (the publish output in
  `Contents/MacOS/`);
- `TGK-x86_64.AppImage`, which an AppImage replaces as a whole (it runs `tgk-mcp` when started with `--mcp`);
- a `TGK.dll` whose informational version equals the release (`X.Y.Z` for `vX.Y.Z`, the title's `X.Y.Z-nightly.N`
  for the nightly) — the client refuses an archive holding another version;
- the release title of the nightly as `Nightly X.Y.Z-nightly.N`.

The client verifies each package against the SHA-256 digest GitHub reports for the asset. Renaming the assets or
changing the archive layout breaks updating for every installed client (they fall back to "Download from GitHub").
The other assets — `TGK-win-x64-setup.exe` and `TGK-osx-*.dmg` — are for first installs only. Packaging scripts:
`packaging/` (macOS bundle and disk image, AppImage, Inno Setup script).

## Server releases

The sync server (`src/TGK.Server`) and its installer have a release line of their own, apart from the client: no
nightly, no pre-releases, just server releases, cut when the server changed (rarely). Installed servers follow it by
themselves: `tgk-server-manage` (`packaging/server/tgk-server-manage.sh`, see [SERVER.md](SERVER.md)) checks every
night and installs a newer version of the same MAJOR.

- **Version:** `<Version>` in `src/TGK.Server/TGK.Server.csproj` (it overrides `Directory.Build.props` for the server
  only), the next server release. `tgk-server --version` and `/api/info` report exactly that (no `+commit`), which
  is what the installer's health check compares to the release.
- **Notes:** [SERVER-CHANGELOG.md](SERVER-CHANGELOG.md), with `## [Unreleased]` and `## [X.Y.Z] - date` sections like
  the client's. Every change to the server or to `tgk-server-manage` goes there (the client's CHANGELOG.md only for
  what client users see).
- **Release:** a tag `server-vX.Y.Z` equal to that version. CI checks the tag and the changelog section, builds and
  tests the server, runs `server-install` (below), then creates the GitHub release `server-vX.Y.Z` ("TGK Server
  X.Y.Z", notes from its changelog section) with `--latest=false`: **a server release must never be the repository's
  "latest" release**, because installed clients update themselves from `releases/latest`. (CI checks this afterwards
  and puts "latest" back on the newest `v*` release if needed.) Published `server-v*` tags and releases are immutable
  like `v*` ones: fix forward with a new PATCH.
- **Pointer:** the rolling release tagged `server` (a pre-release, so never "latest" either) holds the newest server
  release's `tgk-server.version` and `tgk-server-manage.sh`. CI creates it with the first server release and then
  only replaces those two files (`gh release upload --clobber`); it is never deleted or recreated, so
  `releases/download/server/…` keeps answering. Do not edit or delete it by hand.

Every server release must keep publishing these assets (installed servers depend on the names):

- `tgk-server-linux-x64` and `tgk-server-linux-arm64`: the self-contained single-file server, whose `--version`
  prints the release's version (`X.Y.Z`);
- `tgk-server-manage.sh`: the installer, which also replaces itself with the release's copy after each update (and
  that copy writes the systemd units, so it must keep its `write-units` and `admin` commands);
- `tgk-server.version`: one line, the release's version;
- `tgk-server-SHA256SUMS`: `sha256sum` lines for the four files above, checked before anything is installed.

Servers find the newest version in `releases/download/server/tgk-server.version` and download the files from
`releases/download/server-vX.Y.Z/`. They skip a new MAJOR version until the admin runs `tgk-server-manage update
--force`, so a release that needs a step by hand (e.g. a database or protocol change older clients can't follow) goes
out as a MAJOR version with that step in its notes. CI's `server-install` job installs, updates and rolls back a
server with these files on a real systemd machine (`scripts/test-server-install.sh`) on every push and pull request;
a server release waits for it. Client releases and the nightly carry no server files.

## Code signing

**Windows.** CI signs TGK's own files (`TGK.exe`, `tgk-mcp.exe`, `TGK*.dll`) before they are zipped and packed into
the installer, then signs `TGK-win-x64-setup.exe`, and fails the build if any of them lacks a valid signature. It uses
[Azure Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/) (formerly Trusted Signing): a Microsoft
certificate issued to the validated publisher, so SmartScreen's reputation builds up for the publisher rather than
for each new file, and every nightly and release keeps it. Until it is set up the Windows files are built unsigned
and the build shows a warning; SmartScreen then warns about "Unknown publisher" on the installer.

Setting it up (once):

1. In Azure: create an Artifact Signing account (a resource group in your subscription), complete the **identity
   validation** (as an organization or an individual; the certificate shows that name as the publisher) and create a
   **Public Trust** certificate profile.
2. In Microsoft Entra ID: register an app, give it a client secret, and grant it the
   **Artifact Signing Certificate Profile Signer** role on the certificate profile.
3. In GitHub, repository **Settings → Secrets and variables → Actions**:
   - variables `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `ARTIFACT_SIGNING_ENDPOINT` (the region's endpoint, e.g.
     `https://weu.codesigning.azure.net/`), `ARTIFACT_SIGNING_ACCOUNT`, `ARTIFACT_SIGNING_PROFILE`;
   - secret `AZURE_CLIENT_SECRET`.

   The next push to `main` produces a signed nightly (the Windows job logs "Signed N files: CN=…"). Add a line to
   CHANGELOG.md when the first signed build ships.

Pull request builds are never signed. A signature does not remove SmartScreen's warning by itself on day one: it
lifts as the publisher's files are downloaded and run without complaints; signing is what lets that reputation carry
over from one version to the next. The client's in-app updates are not affected by SmartScreen (files TGK downloads
itself carry no "downloaded from the internet" mark).

**macOS.** The .NET SDK signs the executables ad hoc on the macOS runner (Apple Silicon runs only signed code). That
is not a Developer ID signature: Gatekeeper still asks on first launch (README, "Getting started").

## Cutting a release

```bash
# 1. <Version> in Directory.Build.props already holds X.Y.Z (rule 1); main is green.
#    In CHANGELOG.md rename "## [Unreleased]" to "## [X.Y.Z] - YYYY-MM-DD", start a new empty "## [Unreleased]" above
#    it and update the compare links at the bottom; commit and push that first.
git tag -a vX.Y.Z -m "TGK X.Y.Z"
git push origin vX.Y.Z          # CI: tests -> Linux/Windows/macOS builds -> GitHub release "TGK X.Y.Z"

# 2. Bump to the next version (rule 5)
#    edit Directory.Build.props: <Version>X.(Y+1).0</Version>
git commit -am "Start X.(Y+1).0" && git push
```

### A server release

```bash
# 1. <Version> in src/TGK.Server/TGK.Server.csproj holds X.Y.Z (the next server version); main is green.
#    In docs/SERVER-CHANGELOG.md rename "## [Unreleased]" to "## [X.Y.Z] - YYYY-MM-DD", start a new empty
#    "## [Unreleased]" above it; commit and push that first.
git tag -a server-vX.Y.Z -m "TGK Server X.Y.Z"
git push origin server-vX.Y.Z   # CI: server tests + server-install -> release "TGK Server X.Y.Z" (never latest)
                                #     -> the "server" pointer now says X.Y.Z; servers update within a day

# 2. Bump <Version> in src/TGK.Server/TGK.Server.csproj to the next server version (usually X.Y.(Z+1)) and push.
```

If a server release turns out bad, release a fixed PATCH; servers that already took it can go back with
`tgk-server-manage rollback` meanwhile.

## Downloads

- Stable: https://github.com/AlexandruMindra/TGK/releases/latest
- Latest `main` build: https://github.com/AlexandruMindra/TGK/releases/tag/nightly
  (stable file names, e.g. `.../releases/download/nightly/TGK-linux-x64.tar.gz`)
- Sync server: the newest `server-vX.Y.Z` release; its installer is always at
  https://github.com/AlexandruMindra/TGK/releases/download/server/tgk-server-manage.sh
