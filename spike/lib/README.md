# Compile-time references (not committed)

`spike/lib/emby-4.9.1.90/` holds Emby's own SQLite assemblies, copied from the pinned image so the Emby plugin can
compile against them and the Emby journal gate (tests/MovieParadise.Emby.Tests) can run on them: the managed
SQLitePCL.pretty and SQLitePCLRawEx.core, EmbyServer.dll (only for the SQLite provider the server sets at startup) and
the native libsqlite3. They are never committed or shipped. Recreate them with:

```bash
cid=$(docker create emby/embyserver@sha256:50284133433841756686a8da2bb3122a7e2944546d74297f12dc700a731e5e26)
mkdir -p spike/lib/emby-4.9.1.90
for f in SQLitePCL.pretty.dll SQLitePCLRawEx.core.dll Emby.Sqlite.dll EmbyServer.dll; do docker cp "$cid:/system/$f" spike/lib/emby-4.9.1.90/; done
docker cp -L "$cid:/lib/libsqlite3.so.3.49.2" spike/lib/emby-4.9.1.90/
docker rm "$cid"
```
