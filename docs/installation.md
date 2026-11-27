# Installing Movie Paradise on Jellyfin or Emby

The plugin runs on your media server and keeps it and Movie Paradise in step, both ways: watched titles with play counts
and dates, favorites, and (Jellyfin) ratings or (Emby) the To Watch list as a playlist. Everyone on the server links their
own Movie Paradise account. Supported: Jellyfin 12.4 and Emby 4.9 (the minimum versions the plugin is built for).

The addresses, also shown in the Jellyfin and Emby guides of the Movie Paradise app and website:
- Jellyfin repository: `https://plugins.movieparadise.app/jellyfin/manifest.json`
- Emby download: `https://plugins.movieparadise.app/emby/MovieParadise.Emby.dll`

## Before you start
- **Remove an old Movie Paradise webhook for this server.** While a webhook exists for Jellyfin (or Emby) in Movie
  Paradise, the plugin cannot link for that account, and once the plugin is linked, webhooks for that server are off. Delete
  it in Movie Paradise: Settings, Connections, Media Servers.
- **Trakt on the same server.** If the Trakt plugin is connected for a person on this server, the plugin holds that
  person's sync (their page says so) until Trakt is unlinked there.

## Jellyfin
1. In the dashboard, open Plugins, then Manage Repositories, and add a New Repository with the Movie Paradise address
   `https://plugins.movieparadise.app/jellyfin/manifest.json`.
2. Back on Plugins, find Movie Paradise under Available, install it, then restart Jellyfin. Jellyfin checks the download's
   checksum before installing it, and by default installs later versions from the repository by itself.
3. **Link each person** (an administrator does this): Dashboard, Plugins, Movie Paradise, then "Link" next to the
   person. The page shows a code and the address movieparadise.app/oauth/device. The person opens that address, signs in
   to Movie Paradise, enters the code and approves it. Approve codes only there, never on a TV pairing page. Once approved,
   the person shows as "Linked", and the plugin appears in Movie Paradise under Apps with access.
4. **Switches per person** on the same page: sync on or off (off pauses both directions; nothing is lost), report this
   server to Movie Paradise, apply Movie Paradise to this server, apply ratings, and remove watches in Movie Paradise when
   something is marked unwatched here (off until you turn it on).
5. **Server settings** at the bottom of the page apply after Jellyfin restarts.

## Emby
1. Download `MovieParadise.Emby.dll` from `https://plugins.movieparadise.app/emby/MovieParadise.Emby.dll` and check it
   against the published `.sha256` (the same address with `.sha256` added) if you like.
2. Put it in the plugins folder of your Emby server (in Docker: `/config/plugins`), then restart Emby.
3. **Each person links their own account:** user menu, App Settings, then Movie Paradise (under their preferences), then
   "Link my account". The page shows a code and the address movieparadise.app/oauth/device; approve it there as above. The
   administrator sees everyone on the "Movie Paradise (server)" page (Dashboard, Plugins, Movie Paradise) and can start a
   link for someone too.
4. **To Watch** as a private playlist is a switch on the person's page. "Private" means other people on the server do not
   see it in their lists; it is not hidden from someone signed in who has its link.
5. **Good to know:** Emby keeps one watched and favorite record for items it treats as the same title, so a change from
   Movie Paradise shows on all of them. Ratings and resume points are not sent to Emby.

## What syncs
- Watched movies and episodes, both ways, with play counts and dates.
- Favorite movies and shows, both ways.
- Jellyfin: ratings out of 10, both ways (thumbs up and down are not synced). Emby: ratings are not sent to Emby.
- Emby: the To Watch list as a private playlist (shows appear as their episodes), if switched on.
- Resume points are not sent to the server.
- Earlier watches already on the server when you linked are not sent by themselves: "Bring my earlier watches from this
  server" on the plugin page sends them once. If they came from Trakt or another service, Movie Paradise may already have
  them; on Emby they can include items shown as played only because they share a record with one you watched.
- A favorite or a rating alone does not add a title to your Movie Paradise library.
- Sync works on every plan; with Premium, what is playing also shows live in Movie Paradise.

## Upgrading
- Jellyfin: from the repository (automatically, or from the Catalog), then restart.
- Emby: replace the DLL with the new one, then restart.
- The journal (the plugin's own database, see docs/recovery.md) is kept and upgraded on the first start. An OLDER plugin
  refuses a journal a newer one has upgraded: its page then says "Movie Paradise could not start: ... install the newer
  plugin again" and the server keeps running without it.

## Uninstalling
Follow docs/recovery.md: pause first. Uninstalling alone does not stop a running plugin until the server restarts.
