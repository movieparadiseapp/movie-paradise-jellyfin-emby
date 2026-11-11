# Releasing the plugins

## Inputs only the owner has
- **P-10, the production OAuth clients:** one per host, on production (the backend's docs/platform/release-7.0.0.md,
  section 6, and operations.md "Registering apps"):
  1. create it, verified from the start (only a verified app may carry the name Movie Paradise, so a create without
     `--verified` is refused): `docker compose --profile tools run --rm oauth-apps create --name "Movie Paradise for Jellyfin"
     --type public --grant device --grant refresh --scope library:read --scope library:write --scope scrobble:write
     --resource api --verified` (and "Movie Paradise for Emby");
  2. mark it for its server BEFORE anyone connects with it (the mark cannot change afterwards):
     `oauth-apps media-server <app> jellyfin` (or `emby`); only a client marked this way can claim a server for an account;
  3. check it: `oauth-apps show <app>` prints `"verified": true` and `"mediaServerProvider": "jellyfin"` (or `"emby"`).
  Each build bakes its client id (`MovieParadiseClientId`); without one, linking stays off.
- **P-11, hosting:** where the files are served (https). Decided: the repository is
  https://github.com/movieparadiseapp/movie-paradise-jellyfin-emby and the license is MIT (LICENSE), with the Jellyfin
  package distributed under the GPL-3.0 (THIRD-PARTY-NOTICES.md).

A development build is never released: the release is rebuilt with the production client ids.

## Build
From a clean, committed tree (the build refuses uncommitted changes):

```bash
python3 tools/package.py build --release \
  --jellyfin-client-id <production jellyfin client> \
  --emby-client-id <production emby client> \
  --base-url https://<host>/<path>/7.0.0 \
  --timestamp 2026-11-01T00:00:00Z \
  --notes RELEASE-NOTES.md
```

Each host is published twice from fresh copies of the sources and every shipped file must be identical; a publish
directory may hold only the known build products and exactly the shipped DLLs. The output (in `artifacts/7.0.0.0`):

| File | Upload to | Purpose |
|---|---|---|
| `jellyfin/manifest.json` | `<base>/jellyfin/manifest.json` | the Jellyfin repository (the app and website give this address) |
| `jellyfin/movieparadise-jellyfin_7.0.0.0.zip` | `<base>/jellyfin/` | the six DLLs, LICENSE, THIRD-PARTY-NOTICES.md, GPL-3.0.txt and SOURCE.md; Jellyfin checks its MD5 from the manifest |
| `jellyfin/SOURCE.md` | `<base>/jellyfin/` | the GPL source directions (also inside the zip) |
| `emby/MovieParadise.Emby.dll` | `<base>/emby/` | the Emby download (the app and website give this address) |
| `emby/LICENSE` | `<base>/emby/` | the MIT text beside the bare DLL |
| `emby/MovieParadise.Emby.dll.sha256` | `<base>/emby/` | its checksum |
| `emby/movieparadise-emby_7.0.0.0.zip` | `<base>/emby/` | the DLL, the release notes, LICENSE and THIRD-PARTY-NOTICES.md, for archives |
| `emby/release.json` | `<base>/emby/` | version, minimum server, checksum, download address |
| `client-descriptors.json` | (not uploaded) | the file both clients ship |
| `build-info.json` | (kept with the release) | commit, SDK, client ids, input and output hashes |

`targetAbi` (12.4.0.0, 4.9.1.90) is the minimum server version, not a promise for later versions.

## Publish
0. Push the release commit to the public repository and tag it `v7.0.0` BEFORE uploading anything: the Jellyfin
   package's SOURCE.md names that commit as its GPL source, so it must be public first and must never be rewritten.
   Keep every source link in SOURCE.md working for as long as the package is offered (this repository's commit and
   the required libraries' sources; the packager refuses a build whose DLLs reference an unlisted library, whose
   restore resolves a package the list in tools/package.py does not cover, or whose restored packages name other
   commits than that list). The libraries' sources are on their authors' servers: if one of those links stops
   working, the package must come down or the source must be offered from a place of ours.
1. Upload the files above; check that each address answers and that the downloaded zip and DLL match `build-info.json`.
2. Put `client-descriptors.json` into BOTH clients in the same release: the app's `assets/config/media_server_plugins.json`
   and the web's `src/config/media-server-plugins.json`, then check they agree:

   ```bash
   python3 tools/package.py check-descriptors \
     <app>/assets/config/media_server_plugins.json <web>/src/config/media-server-plugins.json \
     --release artifacts/7.0.0.0
   ```
3. Ship the app and deploy the website together: their Jellyfin and Emby guides lead with the plugin from then on.

## Local package smoke (development)
`--smoke-base-url http://127.0.0.1:<port>` (loopback only) writes a development manifest for testing an install on a local
server; serve the output inside that server's network namespace. docs/compatibility.md ("D2") records the last run.
