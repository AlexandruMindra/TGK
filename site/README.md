# TGK website

The one-page site at https://tgk.aptsolutions.ro: what TGK is, downloads for Windows, Linux and macOS, the sync
server, and the changelogs. Plain HTML, CSS and JavaScript, no build tools and no third-party code.

Live data comes straight from the browser, so the page never needs a redeploy for it:

- **Downloads** link to `releases/latest/download/<file>`, so they always serve the newest stable release; the
  version and date shown come from the GitHub API (`releases/latest`).
- **Changelogs** are read from `CHANGELOG.md` and `docs/SERVER-CHANGELOG.md` on `main`
  (`raw.githubusercontent.com`) when the section comes into view.
- **This server's state** comes from `/api/info` on the same origin.

If GitHub cannot be reached, the static text and links stay.

## Build and preview

```bash
site/build.sh                                   # -> dist/site/ and dist/site.tar.gz (pages + icon + screenshots)
python3 -m http.server 8765 --directory dist/site
```

The icon and screenshots are not copied into `site/`: the build takes them from `assets/icon.png` and
`docs/images/`.

## Hosting (tgk.aptsolutions.ro)

- **HAProxy** (CT102 `FE`) ends TLS and routes by path: `tgk.aptsolutions.ro/api/` → `be_tgk` (tgk-server,
  10.9.8.210:5080), everything else → `be_tgk_site` (nginx, 10.9.8.210:8080).
- **nginx** in CT6007 `tgk` serves `/var/www/tgk-site` with [nginx.conf](nginx.conf)
  (`/etc/nginx/sites-available/tgk-site`): a strict Content-Security-Policy that allows only this origin plus
  `api.github.com` and `raw.githubusercontent.com`.
- **nftables** in the container lets only HAProxy (10.9.8.2) reach ports 5080 and 8080.

## Deploy a new version

From the repository, with the archive copied to the Proxmox host (e.g. `/tmp/tgk-site.tar.gz`):

```bash
pct push 6007 /tmp/tgk-site.tar.gz /root/tgk-site.tar.gz
pct exec 6007 -- bash -c '
  set -e
  rm -rf /var/www/tgk-site.new && mkdir /var/www/tgk-site.new
  tar --no-same-owner -C /var/www/tgk-site.new -xzf /root/tgk-site.tar.gz
  chmod -R u=rwX,go=rX /var/www/tgk-site.new
  rm -rf /var/www/tgk-site.old && mv /var/www/tgk-site /var/www/tgk-site.old && mv /var/www/tgk-site.new /var/www/tgk-site
  rm /root/tgk-site.tar.gz'
```

`--no-same-owner` matters: the container is unprivileged, and the archive's owners (from the machine that built it)
do not exist there. The previous version stays in `/var/www/tgk-site.old` until the next deploy.
