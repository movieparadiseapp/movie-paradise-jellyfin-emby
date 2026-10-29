# Compile-time references (not committed)

`spike/lib/emby-4.9.1.90/` holds Emby's own SQLite assemblies, copied from the pinned image so the Emby spike can
compile against them. They are never committed or shipped. Recreate them with:

```bash
cid=$(docker create emby/embyserver@sha256:50284133433841756686a8da2bb3122a7e2944546d74297f12dc700a731e5e26)
mkdir -p spike/lib/emby-4.9.1.90
for f in SQLitePCL.pretty.dll SQLitePCLRawEx.core.dll Emby.Sqlite.dll; do docker cp "$cid:/system/$f" spike/lib/emby-4.9.1.90/; done
docker rm "$cid"
```
