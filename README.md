# Movie Paradise for Jellyfin and Emby

Plugins that keep a Jellyfin or Emby server and Movie Paradise in step, both ways, for every person on the server who
links their account.

- docs/installation.md: installing, linking, what syncs, upgrading.
- docs/recovery.md: stopping, rolling back, the journal, relinking.
- docs/releasing.md: building and publishing a release (tools/package.py).
- docs/compatibility.md: what was verified on the pinned servers, and how.

Layout: `src/MovieParadise.Sync.*` is the shared engine; `src/MovieParadise.Jellyfin` and `src/MovieParadise.Emby` are the
two hosts (Jellyfin ships the engine as its own DLLs, Emby as one DLL). Tests: `dotnet test MovieParadise.MediaServer.sln
-m:1` (the Emby builds need spike/lib, see spike/lib/README.md) and `python3 -m unittest tools/test_package.py`.

## License

The source code is MIT-licensed (LICENSE). The Jellyfin package is built against Jellyfin's GPL-3.0-only libraries, so
that package is distributed under the GPL-3.0 (licenses/GPL-3.0.txt) with its source offer in SOURCE.md;
THIRD-PARTY-NOTICES.md lists every library the plugins use and what each package contains.
