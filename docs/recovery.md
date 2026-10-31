# Stopping, rolling back and recovering

## The journal
Each plugin keeps its own database, the journal, in the server's plugin data folder:
- Jellyfin: `<config>/plugins/MovieParadise.Jellyfin/journal.db`
- Emby: `<config>/plugins/MovieParadise.Emby/journal.db`

In Docker, `<config>` is the folder mounted at `/config`. The journal holds each person's link, what was already sent and
received, the To Watch playlist's owner mark (Emby) and the work still owed. **Never delete it**: a deleted journal
forgets the links and everything the plugin was keeping track of, so a relink starts from nothing. Back it up with the
server stopped (copy the file).

## Rolling back (in this order)
1. **Stop new work.** Turn sync off for every person who is linked (their switch on the plugin page: off pauses both
   directions and nothing is lost), or stop the server. Uninstalling alone does NOT stop it: the plugin keeps running in a
   running server until the server restarts.
2. **Keep the journal** where it is (see above).
3. **Fence it in Movie Paradise:** Settings, Connections, Apps with access, then disconnect the plugin for each person who
   wants to stop. This revokes the server's access and releases the server for webhooks, so a webhook can be set up again
   if wanted.
4. **Remove the plugin:** Jellyfin, uninstall it (Dashboard, Plugins); Emby, delete `MovieParadise.Emby.dll` from the
   plugins folder.
5. **Restart the server.** The plugin is no longer loaded; the journal stays untouched for a later reinstall.

What was already synced stays where it is, in Movie Paradise and on the server; nothing is undone.

## When Movie Paradise switches a service off
Movie Paradise can turn its write or live-scrobble service off for a while (its own rollback). The plugin then keeps
everything it still owes exactly as it was, with the same request and the same key, and sends nothing for that
service; it looks again every few minutes and carries on once the service is back. Nothing is refused or lost because of
the pause. Live progress while scrobbling is off is not kept: it is of the moment.

One limit comes from Movie Paradise itself: a finished play sent as a scrobble is accepted for the first time only
within 24 hours of the moment it ended, and Movie Paradise keeps the record of an accepted stop for 24 hours. While that
record lasts, a stop it had already processed is answered from its receipt and one it had admitted but not processed is
recovered. A stop that waited longer than that, never accepted or with its record gone, is settled from Movie Paradise's
own state instead; if that state cannot decide it, the play shows under "Items to look at".

## Relinking
Reinstall the same or a newer plugin version (the journal is picked up), then link again from the plugin page. An account
that still has a webhook for this server in Movie Paradise cannot link until that webhook is deleted.

## When the page says "Movie Paradise could not start"
The plugin failed to start and the server runs on without it. The message says why. The usual cause is an older plugin
over a journal a newer one has already upgraded ("the plugin's database is at version N, newer than this plugin"): install
the newer plugin again. Fix the cause, then restart the server. The server's log has the full error.

## The To Watch playlist needs a look (Emby)
If the playlist could not be confirmed after an interruption, the person's page says so. Delete any playlist named
"Movie Paradise To Watch" that the person did not make, then press "Reset my To Watch playlist" on their page; the next pass
creates it again.

## Items to look at
"N items need a look in Movie Paradise" on the page: the plugin reports titles it could not match exactly, and watches it
could not send, instead of guessing.
