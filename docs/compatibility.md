# Compatibility report (Phase S spike)

What was exercised, against which exact artifacts. Nothing here claims support beyond what ran.

## Jellyfin

**Artifacts.**
- Image: `jellyfin/jellyfin@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771` (tag `12.4`,
  built 2026-10-26). Server runtime .NET 10.0.14 on Debian 13.
- SDK: `Jellyfin.Controller` and `Jellyfin.Model` 12.4.0 (net10.0), referenced with `ExcludeAssets="runtime"`.
- Build machine: .NET SDK 10.0.113 (Arch). The ASP.NET Core targeting pack is restored from NuGet
  (`AllowMissingPrunePackageData`), because this machine has no system targeting pack.
- Spike plugin: `spike/Jellyfin.Diagnostics` plus a netstandard2.0 library, `spike/Shared.Probe`. Only the two
  spike DLLs are shipped (no server assemblies).

**Loading and lifecycle.**
- Dropping the two DLLs into `/config/plugins/MovieParadiseSpike_0.0.1.0/` loads both assemblies and registers the
  plugin.
- `IPluginServiceRegistrator` + `IHostedService` run: `StartAsync` at boot, `StopAsync` on a graceful restart (both
  logged).
- The netstandard2.0 library loads. At runtime the host offers System.Text.Json 10.0, Newtonsoft.Json 13,
  Microsoft.Data.Sqlite 10.0.14, Microsoft.EntityFrameworkCore.Sqlite 10.0.14 and SQLitePCLRaw 2.1.13 (with the
  `e_sqlite3` provider).
- **Storage decision input:** SQLite is available from the host (Microsoft.Data.Sqlite + the e_sqlite3 native
  provider are already loaded), so nothing native needs shipping on Jellyfin.

**User context.**
- A plugin controller under `[Authorize]` gets the caller from the `Jellyfin-UserId` claim. Admin and a normal user
  each resolve to themselves; no token is 401.
- A normal user cannot list configuration pages (`GET /web/ConfigurationPages` is 403) and cannot read plugin
  configuration (403). They CAN fetch a page's HTML by name (200), but no menu shows it to them.
- **P-8 input:** standard plugin pages are admin-only in 12.4. Self-service linking for normal users would need a
  page served by the plugin's own controller on the same origin. 7.0.0 default: admin-initiated linking per user.

**Library and identity.**
- `ILibraryManager.GetItemList` (Movie, Series, Episode; recursive) returns `ProviderIds`.
  - Movies: Tmdb, Imdb, plus TmdbCollection.
  - Series: Tmdb, Tvdb, Imdb.
  - Episodes: the EPISODE's own Tvdb, Tmdb and Imdb ids (from NFO `uniqueid`, filled online when missing).
  - Episodes also expose `ParentIndexNumber`, `IndexNumber` and `SeriesId`.
- **Multi-episode file:** `Andor S01E02-E03.mkv` is ONE item with `IndexNumber 2`, `IndexNumberEnd 3` and one set of
  provider ids (the first episode's). The second episode has no exact id on the server. **Per plan rule, such a file
  is reported as an unsupported mapping.**
- **Versions:** `Dune (2021) - 1080p.mkv` and `- 720p.mkv` form one Movie item with two media sources (ids differ).
  Playback reports the `MediaSourceId`.

**Event ordering for one real completed play** (a normal user, a 60 s file):
1. `UserDataSaved` reason `PlaybackStart` arrives BEFORE the `PlaybackStart` event, and PlayCount is already
   incremented.
2. `PlaybackStart`, then `PlaybackProgress` events. The server also emits its own ticks.
3. `UserDataSaved` reason `PlaybackProgress` during play.
4. At stop: `UserDataSaved` reason `PlaybackFinished` arrives BEFORE `PlaybackStopped`, which carries
   `PlayedToCompletion: true`, the `PlaySessionId` and the `DeviceId`.

- **Short items:** items under the server's minimum resume duration (default 300 s) are marked Played immediately
  and keep no resume position. Smoke media must be longer than 300 s, or the smoke lowers `MinResumeDurationSeconds`,
  to observe real resume and Played behavior.

**Manual actions** (the server's HTTP API, as a normal user):
- mark played / unplayed: `TogglePlayed`. Unplayed sets PlayCount 0 and LastPlayedDate null.
- favorite: reason `UpdateUserRating`, the same reason as a thumbs-up, so the reason does not say which field
  changed; fields must be compared.
- a numeric rating via `POST /UserItems/{id}/UserData {"Rating": 8.5}`: reason `UpdateUserData`. It also set `Likes`
  to true.
- a thumbs-up via `POST /UserItems/{id}/Rating?likes=true`: reason `UpdateUserRating`, and it OVERWROTE the numeric
  Rating to 10.
- **Rating rule input:** a Likes-driven change (Rating jumping to 10 or 0 together with Likes) must not be exported
  as a numeric rating. Export a numeric rating only from a numeric change.

**Saves without side effects.** `SaveUserData` setting Rating, IsFavorite or PlaybackPositionTicks on a played item
left Played, PlayCount and LastPlayedDate unchanged.

**Playlists.**
- `IPlaylistManager.CreatePlaylist { Public = false, UserId }` creates a playlist the other user cannot see
  (`IsVisible == false`, no shares).
- Adding a Series EXPANDS it into its episodes (and an episode added separately appears twice).
- **To Watch input:** on Jellyfin a playlist cannot hold a show as a show. Movies plus whole series (expanded), and
  never episodes of the same show again. This is Emby's scope; Emby is checked separately.

**Trakt plugin** (catalog `Trakt` 33.0.0.0, targetAbi 12.1.0.0):
- Installed through `/Packages/Installed/Trakt`, active after a restart.
- Its per-user settings live in `configurations/Trakt.xml`, readable from our plugin, as `TraktUsers/TraktUser` with
  `LinkedMbUserId` and the flags `Scrobble`, `PostWatchedHistory`, `PostUnwatchedHistory`, `PostSetWatched`,
  `PostSetUnwatched`, `SkipWatchedImportFromTrakt`, `SkipUnwatchedImportFromTrakt`,
  `SkipPlaybackProgressImportFromTrakt`, `SynchronizeCollections`.
- **P-6 input:** "Trakt is reporting for this user" = a TraktUser with this `LinkedMbUserId` and an access token,
  where any of `Scrobble`, `PostWatchedHistory`, `PostSetWatched` is true or the watched import is not skipped.
  Readable, so the per-user check is implementable.

**Not yet exercised on Jellyfin:**
- a resume position from real playback (needs media longer than 300 s);
- two simultaneous plays;
- a play crossing a plugin restart.

All three move to the J smoke.

## Emby

(pending)
