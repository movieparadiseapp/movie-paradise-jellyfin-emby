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
- **P-11, hosting:** where the files are served (https), the repository name and the license.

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
| `jellyfin/movieparadise-jellyfin_7.0.0.0.zip` | `<base>/jellyfin/` | the six DLLs; Jellyfin checks its MD5 from the manifest |
| `emby/MovieParadise.Emby.dll` | `<base>/emby/` | the Emby download (the app and website give this address) |
| `emby/MovieParadise.Emby.dll.sha256` | `<base>/emby/` | its checksum |
| `emby/movieparadise-emby_7.0.0.0.zip` | `<base>/emby/` | the DLL and the release notes, for archives |
| `emby/release.json` | `<base>/emby/` | version, minimum server, checksum, download address |
| `client-descriptors.json` | (not uploaded) | the file both clients ship |
| `build-info.json` | (kept with the release) | commit, SDK, client ids, input and output hashes |

`targetAbi` (12.4.0.0, 4.9.1.90) is the minimum server version, not a promise for later versions.

## Publish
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
