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

## Jellyfin: the J3 smoke (Oct 30, plugin ab32e03 on Jellyfin 12.4)

The plugin as built (Release, our DLLs only, with a meta.json) in the same pinned container, against a local platform
build of `platform/plugins-api` (app role on :4300 with the write executor, platform role on :4100, a fresh database at
migration 718, quotas off), a dev OAuth client from `oauth-apps create` + `oauth-apps media-server ... jellyfin`, and two
local accounts (one Free, one Premium). Jellyfin reaches the platform at the bridge address (`ApiBase`
`http://172.17.0.1:4100/`); the resource stayed the default of that time, `https://developer-api.movieparadise.app`
(the pre-rename host; the default is `https://platform.movieparadise.app` since Nov 3). The platform's issuer must be an
https identifier; it is not the address requests go to.

**Exercised and passing:**
- Loading: "Loaded plugin: Movie Paradise 7.0.0.0"; the journal is created in the plugin's data folder; the page API
  answers (admin-only).
- P-6 from the real Trakt.xml: the user the Phase S Trakt plugin linked is Blocked, the other Clear.
- Linking: the device code shown, approved as the account, then /v1/me, the claim (a membership for the account with
  the server's SystemId and the label) and the publication; the first pass "ok". The baseline: 8 items, 40 field
  observations, nothing played.
- Server -> MP: a favorite of a title not in the person's MP library goes to review ("not_in_library": a favorite never
  tracks a title); a TogglePlayed sends history (the title, absent from the fresh catalog, fetched through B9 first); a
  favorite toggle then reaches MP (favorite true); an unplayed with the opt-in on goes as watched/remove and MP's watch
  is removed.
- MP -> server: a rating set in MP reaches Jellyfin (8). **Own-save gate PASSED:** the save's callback carried its
  application ids (the rating observation is NonExportable, no pending application left, the pair (8,8)), and no
  outbound rating action was made.
- Playback (Premium): start, progress, stop through Jellyfin's session API -> the scrobble route, Processed; two
  simultaneous plays both Processed (one retried after a 503 from the backend's scrobble capacity); pause and resume go
  out as live scrobbles; a play begun before a container restart and stopped after it completes (Processed).
- A playback without a PlaySessionId: Jellyfin makes none either; nothing is journaled, one "unidentified_play" review
  item.
- Library access: a user limited to the Shows library is enumerated with shows only; an MP favorite of a movie that user
  cannot see is never applied (no pair, no pending application, no observation; their data stays unfavorited).
- The claim: creating a Jellyfin webhook for the account answers 409 integrationConflict while the plugin holds it; the
  app's ownership read shows the plugin and the server's label. Unlink: Unlinked at once with one pending release; the
  release removes the membership and revokes the tokens; a webhook can be created afterwards (201).

**Found, by design or to note:**
- Versions: playing one version of a movie (Dune 1080p) makes Jellyfin mark the other version (720p, a separate item with
  the same ids) played with reason **TogglePlayed**, the same reason as a person's toggle. The plugin journals it as an
  explicit played for the same title; in the smoke MP deduplicated it (one watch). Reported to the review as a
  compatibility note.
- Access granted back after an application found the item inaccessible: the value arrives with the daily sweep (no event
  tells the plugin that access changed). Not waited for in the smoke.
- P-10: `oauth-apps create` refuses a name containing "Movie Paradise" for an unverified app; the production clients are
  created, verified, then named.

**Not exercised live (covered by the engine's tests, or left):** a restart at each link phase, a relink to another
account, a parental restriction (library access only), the ItemAdded path with a new media file, which real clients
omit PlaySessionId (no client apps in the smoke), and the page in the dashboard (its API calls were exercised).

## Emby

**Artifacts.**
- Image: `emby/embyserver@sha256:50284133433841756686a8da2bb3122a7e2944546d74297f12dc700a731e5e26` (tag `4.9.1.90`).
  Server runtime **.NET 8.0.11**.
- SDK: `MediaBrowser.Server.Core` 4.9.1.90 (netstandard2.0, `ExcludeAssets="runtime"`).
- Compile-only extras: System.Text.Json 8.0.5 and System.Memory 4.6.0. System.Memory is pinned because STJ 8 pulls
  an older one than MediaBrowser.Controller needs.
- Spike plugin: `spike/Emby.Diagnostics`.
- `spike/ApiDump`: a MetadataLoadContext tool that prints real members, because Emby's XML docs are incomplete.

**Loading and lifecycle.**
- **Emby loads only plugin assemblies from `/config/plugins` (flat) and does NOT resolve a plugin's other DLLs
  there.** With `Shared.Probe.dll` beside the plugin, the entry point failed (`FileNotFoundException`). With the
  shared source compiled into the plugin assembly, it runs.
- **Phase C input:** the Emby build compiles the shared engine INTO one DLL (linked sources); only Jellyfin can load
  the engine as a separate DLL.
- `IServerEntryPoint.Run` runs at boot. **`Dispose` left no trace on a container restart (SIGTERM)**, so there is no
  reliable shutdown hook: every journal step must be durable when it happens (already required).
- Host libraries at runtime: System.Text.Json **8.0**, ServiceStack.Text 6, and SQLite through **Emby.Sqlite +
  SQLitePCL.pretty 1.2.2 + SQLitePCLRawEx.core**. There is no Microsoft.Data.Sqlite.
- **Storage decision input:** SQLite is available from the host on BOTH servers, but through DIFFERENT APIs:
  Microsoft.Data.Sqlite on Jellyfin, SQLitePCL.pretty on Emby. The engine needs one transactional `IStore` with two
  thin host adapters, and nothing native is shipped. The engine compiles against the STJ 8 surface, because .NET 8
  is the lowest runtime.

**User context.**
- ServiceStack-style routes (`[Route]` + `[Authenticated]` request DTOs, a service implementing `IService,
  IRequiresRequest`) get the caller from `IAuthorizationContext.GetAuthorizationInfo(Request).UserId` (internal
  long). Admin and a normal user each resolve to themselves; no token is 401.
- **A normal user CAN list and open a page with `EnableInUserMenu = true`** (200), unlike Jellyfin.
- **P-8 input:** on Emby each user can link themselves from the user menu; on Jellyfin the admin starts linking.

**Library and identity.**
- `InternalItemsQuery { IncludeItemTypes = {"Movie","Series","Episode"}, Recursive }`. Items have long internal ids
  and `ProviderIds` (movies Tmdb/Imdb, series Tmdb/Tvdb/Imdb, episodes their own Tvdb/Tmdb/Imdb).
- The query also offers `AnyProviderIdEquals` / `AnySeriesProviderIdEquals` for mapping by external id.
- Multi-episode file `S01E02-E03`: one item, `IndexNumberEnd 3`, the first episode's ids only. Unsupported, as on
  Jellyfin.
- **Versions:** `Dune (2021) - 1080p.mkv` / `- 720p.mkv` became TWO Movie items here, without provider ids (the
  folder's NFO name matched neither file and nothing grouped them).
- **Mapping input:** on Emby several items can share one external id. The mapper keeps a one-to-many map and never
  assumes uniqueness.

**Event ordering for one real completed play:** the same as Jellyfin.
1. `UserDataSaved PlaybackStart`, with PlayCount already 1, then `PlaybackStart`.
2. Progress events. The server's own ticks have `IsAutomated = true`; `EventName` says Pause/TimeUpdate.
3. `UserDataSaved PlaybackFinished`, then `PlaybackStopped` with `PlayedToCompletion = true`.

- The same short-item behavior (played at once under the minimum resume duration).
- `UserItemData` has `RatingLastModified` and `PlaystateLastModified`, but plugin saves did not move them, so they
  cannot date plugin-originated changes.

**Manual actions:**
- played / unplayed: `TogglePlayed`;
- favorite: `UpdateUserRating`;
- a client `POST /Users/{id}/Items/{id}/UserData {"Rating": 8.5}` was saved with reason **`Import`** and did NOT set
  Rating;
- the Likes endpoint answered 200 and saved nothing (Emby 4.9 user data has no Likes).
- **Inputs:**
  - `Import` on Emby also covers client user-data edits, so the plan's "Import is non-exportable" rule is safe but
    also blocks those edits.
  - **No standard Emby client path sets a numeric rating, so MP ratings written to Emby may not be visible to users.**
    The ratings-OUT value on Emby needs a UI check (owner item).

**Saves without side effects.** `SaveUserData` setting Rating, IsFavorite or PlaybackPositionTicks left Played,
PlayCount and LastPlayedDate unchanged.

**Playlists.** `CreatePlaylist { IsPublic = false, User }` is invisible to the other user. A Series expands into its
episodes; a duplicate episode was skipped (unlike Jellyfin). Members are ordered episodes first, then movies.

**Trakt plugin** (Emby catalog `Trakt` 3.8.11):
- It has no plugin configuration (a non-generic BasePlugin). Per-user settings live in **typed user settings under
  the key `trakt`** (`Trakt.Model.TraktUser`: AccessToken, LinkedMbUserId, PostWatchedHistory,
  SyncManualPlaystateChanges, SkipUnwatchedImportFromTrakt, SyncCollection, ...).
- Our plugin reads them with `IUserManager.GetTypedUserSetting(internalId, "trakt")`. Before a link, defaults come
  back with no AccessToken.
- **P-6 input:** "Trakt reports for this user" = AccessToken present AND (PostWatchedHistory OR
  SyncManualPlaystateChanges).

## Emby: the journal on Emby's SQLite (E1, Oct 30)
The Emby plugin keeps its journal in its own SQLite file through the server's SQLitePCL.pretty 1.2.2
(`src/MovieParadise.Sync.EmbySqlite`, compiled into the plugin). Found while building the gate
(`tests/MovieParadise.Emby.Tests`, run on the pinned image's own managed and native files):
- **The provider is the server's.** SQLitePCLRawEx.core has no bundled provider: EmbyServer.dll sets
  `SQLitePCLEx.SQLite3Provider_sqlite3` (imports `sqlite3`) at startup, before plugins run. The plugin uses it as set;
  the gate sets the same class from the image's EmbyServer.dll beside the image's libsqlite3 3.49.2.
- **An empty string binds as NULL.** Every text bind of the wrapper (string and char span) turns `""` into NULL, so a
  NOT NULL column refused our first insert. The adapter writes an empty string as an empty BLOB cast to TEXT
  (`CAST($n AS TEXT)`), which is exactly `''` (typeof text, equal to `''`).
- **Text is a C string.** A NUL inside a string cuts the value short on both write and read. The adapter refuses such a
  string (ArgumentException) instead of storing a shortened one. The engine's own strings are ids, JSON (STJ escapes
  NUL) and fixed words; the one outside string stored raw is a client's play session id, so a client sending a NUL in it
  loses that one event (the host's handlers catch it), never a shortened id.
- **Errors carry only codes.** SQLitePCL.pretty's exception has no message; the adapter rethrows it as
  `EmbyJournalException` with the code, the extended code and the statement text (values are bound, never in it).
- Gate: the journal contract (JournalTests) and the Intake, Outbound and J1a engine suites run through the Emby journal:
  89 tests, all passing (one asserts the native library really is the image's 3.49.2), besides the same suites on
  Microsoft.Data.Sqlite.

## Emby: the host (E2, Oct 30; design v11, live checks in E3)
- **One DLL.** `src/MovieParadise.Emby` compiles the engine's sources (Core, Api, Persistence, Engine) and the Emby journal
  into `MovieParadise.Emby.dll`; a test asserts it references only the server's and the framework's assemblies.
- **Shared user-data records are Emby's semantics (design v6 to v11).** Emby keeps one record per STORED user-data key, and
  keys are untyped strings: a Movie keys on its raw TMDB id, a Series on its raw TVDB id, an Episode on its series' key plus
  "000" season and "000" episode, a Season on the series key plus "000", an album-less Audio track on its bare name
  (decompiled 4.9.1.90 key builders, the strings in every GetUserDataKeyInternal, SDK-executed keys). No public query lists
  the items of a record, and stored keys can lag the metadata. The plugin therefore never relies on membership:
  exports come only from events on the item the person acted on, writes only follow Movie Paradise changes, any playback of
  the user holds every application, resume out is off on Emby (P-4 revised), and alternate versions whose ids disagree make
  a "mark played" non-exportable (BaseItem.MarkPlayed saves every version with TogglePlayed; MarkUnplayed only the one).
  An MP change shows on every item Emby keeps on the same record, as a click in Emby does (P-13).
- **Save reasons.** Emby 4.9 has no UpdateUserData reason; `UpdateHideFromResume` has the same value as `Import` (6), so
  both arrive as Import and never export. The plugin's own saves use TogglePlayed (played changes) or UpdateUserRating.
- **Access.** `BaseItem.IsVisible(user)` is `LibraryManager.FilterItemsToIdsForUser` (library access and parental rules); every
  read and save goes through it.
- **Playback.** `SessionInfo.NowPlayingItem` is only the last updated play; the host keeps its own set of plays from the
  events and checks `SessionInfo.GetPlaySessionInfo(id)` live, never expiring a play by age.
- **P-6.** The Trakt plugin's typed user setting "trakt": no setting type registered (Trakt not installed) or no setting is
  Clear; a string AccessToken decides Clear or Blocked; any other shape, or an exception, is Unknown and blocks.
- **To Watch.** `IPlaylistManager.CreatePlaylist` persists the playlist before the plugin can tag it with its owner token (a
  provider id `MovieParadiseOwner` saved with `UpdateItem`), so the creation is journaled as attempted first; contents are
  set by a diff of the playlist's entries (`InternalItemsQuery.ListIds`; entries removed by `ListItemEntryId`).
- **Pages.** The user page (user menu, App Settings, Movie Paradise: each person links themselves; D2 browser check) and the admin page run their scripts from
  `data-controller="__plugin/..."` modules, registered as their own plugin pages.

## Emby: the E3 smoke (Oct 30, plugin 3f18199 + one tagging change, on Emby 4.9.1.90)
The plugin as built (Release, the one DLL) in the pinned container, with the Phase S spike plugin moved aside, against the
J3 local platform (platform role :4100, app role :4300, migration 718) and a dev OAuth client from `oauth-apps create` +
`oauth-apps media-server ... emby`; Emby reaches the platform at `http://172.17.0.1:4100/`.

**Exercised and passing:**
- Loading: the entry point starts; the journal is created on Emby's own SQLite (the server's provider, migration 7).
- The page API: no token 401; an ordinary user on every admin route 403; each person's own status only.
- P-6 from the typed setting with the Trakt plugin installed: the user linked to Trakt in Phase S is Blocked, the admin Clear.
- Self link from the user route: the code shown, approved as the Premium account (`/v1/developer/oauth/device` + the
  decision), Linked, the first pass "ok".
- The enumeration sees every copy (both Dune versions, both Fight Club copies): queries are not grouped by title.
- Server -> MP: a TogglePlayed sends history (done); a series favorite of a title not in the MP library goes to review
  (not_in_library), as on Jellyfin; a client user-data edit (Emby's Import) is observed, never exported, and is no watch.
- MP -> server and the own-save gate: an MP favorite of Fight Club is written to one copy (its callback is ours:
  NonExportable, no action); the other copy shows it too (Emby's shared record) with no event and nothing exported.
- To Watch: a private playlist created with the watchlisted show expanded to its episodes; the person's own playlist with
  the same name untouched; another user does not list it.
- Playback (Premium): start, progress, stop through Emby's session API -> the scrobble route, Processed; the start's owner
  and the stop's watch evidence recorded; a title the catalog does not know goes to review (title_not_found).
- A multi-episode file marked played sends nothing, one unsupported_multi_episode review item.
- Unlink: Unlinked at once with one pending release, then released.

**Found, to note:**
- **The owner tag does not persist on a new playlist.** Emby keeps a playlist as an .m3u file; a provider id set right after
  `CreatePlaylist` (through `ILibraryManager.UpdateItem`, then `BaseItem.UpdateToRepository`) is not in the database row,
  while the same id set through Emby's own item editor on an existing playlist is kept. So a crash between the creation and
  the recorded id finds nothing by token and goes to review (the person deletes the stray copy and resets), which the design
  already allows; adoption by token is not available on Emby 4.9.
- **Emby raises playback events after the HTTP call returns.** A stop sent within milliseconds of its start can be handled
  before the start: it becomes an unidentified_play review item (never a watch). Fixed after the smoke (r84): such a stop
  closes the session for good (an evidence row owned by no account, already consumed), so the late start makes no play and
  no live scrobble, and a repeat of the stop is never evidence; a user's playback events are handled one at a time.
- Another user can read a private playlist's entries by its id (not in their lists), the same for the person's own private
  playlist made through Emby's API: Emby's behavior, not the plugin's. "Private" on Emby keeps a playlist out of other
  people's lists; it is not confidentiality against a signed-in user who knows its id.

**Not exercised live:** the pages in a browser (their API calls were exercised), a restart at each link phase, the shared
record of a movie and a show with the same number (no such media in the container), the ItemAdded refresh of the playlist
with a new episode file, versions_disagree (no alternate versions with different ids), and any-playback holding an
application.

## Conclusions for the plan (inputs to Phase B/C)
1. **Engine packaging:** the engine source is compiled INTO each host DLL (linked sources), which Emby requires.
   Jellyfin could load a separate DLL, but one shape for both is simpler. Shipped files: one DLL per host.
2. **Storage:** a transactional `IStore` over the host's own SQLite, with a Jellyfin adapter (Microsoft.Data.Sqlite)
   and an Emby adapter (SQLitePCL.pretty / Emby.Sqlite). Nothing native ships.
3. **Target surface:** netstandard2.0 compiled against System.Text.Json 8 (Emby .NET 8, Jellyfin .NET 10).
4. **Linking (P-8):** Emby self-link from the user menu; Jellyfin admin-initiated.
5. **Episode identity (B3/B4):** both hosts expose the episode's own Tvdb/Tmdb/Imdb ids. A multi-episode file
   carries only its first episode's ids, so it is reported as unsupported.
6. **Completion detection:** ONLY the `PlaybackStopped` event with `PlayedToCompletion = true`, one decision per
   (installation, server user, `PlaySessionId`). The `PlaybackFinished` save also fires for INCOMPLETE stops (see the
   follow-up), and the `PlaybackStart` save already increments PlayCount, so neither save is evidence of a completed
   watch. On Premium every stop, incomplete ones included, goes through scrobble and MP decides.
7. **Field changes:** compare fields, never trust the save reason alone (favorite and likes share
   `UpdateUserRating`; Emby client edits arrive as `Import`).
8. **Ratings:** decided by the verified save reason plus the changed fields, never by the value (see the
   follow-up).
   - Jellyfin: a numeric rating is exported only from an `UpdateUserData` save whose Rating changed;
     `UpdateUserRating` saves export only an IsFavorite change, never their Rating side effect (thumbs).
   - Emby has no client rating path, so the value of ratings OUT on Emby is an owner question (P-12).
9. **Versions:** one item with several sources on Jellyfin; possibly several items on Emby. The mapper is
   one-to-many.
10. **Trakt (P-6):** the settings are readable on both, but reading them does not prove what they disable. **7.0.0
    rule: MP sync for a server user is blocked while that user has a native Trakt connection on that server**
    (Jellyfin: a TraktUser with this LinkedMbUserId and an AccessToken; Emby: the typed setting `trakt` with an
    AccessToken), whatever the flags say. Unlinking Trakt there unblocks it. Unknown shapes block.
11. **Short media:** smokes use media longer than 300 s, or lower `MinResumeDurationSeconds`.

## Follow-up (after the buddy review)

**Diagnostic routes are redacted.** The Trakt routes return credential-presence booleans and flags only, never
tokens.

**Real SQLite on both hosts:** one plugin-owned file, WAL, `synchronous=FULL`, no shipped native assets.

| Step | Jellyfin (Microsoft.Data.Sqlite 10.0.14, SQLite 3.53.3) | Emby (SQLitePCL.pretty 1.2.2) |
| --- | --- | --- |
| Two related rows in one transaction | both committed | both committed |
| An explicit rollback | the row absent | the row absent |
| `docker kill` while a transaction holds an uncommitted row | absent after restart | absent after restart |
| `docker kill` right after a commit | present after restart | present after restart |

**Storage decision:** a transactional `IStore` with two adapters is proven.

**Incomplete vs complete stop** (a 400 s file, longer than the minimum resume duration; identical on both hosts):

| Play | Saves | `PlaybackStopped` |
| --- | --- | --- |
| stopped at 120 s | PlaybackStart (PlayCount 1) → PlaybackProgress (pos 60 s) → **PlaybackFinished with Played false, pos 120 s** | `PlayedToCompletion: false` |
| stopped at 390 s | PlaybackStart (**PlayCount 2**) → PlaybackProgress → PlaybackFinished with Played true, pos 0 | `PlayedToCompletion: true` |

- `PlaybackFinished` is NOT a completion signal.
- PlayCount counts started plays, so abandoned ones count too.

**Jellyfin rating and likes, one item, in order:**

| Action | Reason | Rating | Likes |
| --- | --- | --- | --- |
| numeric 8.5 (`POST /UserItems/{id}/UserData`) | UpdateUserData | 8.5 | true (side effect) |
| thumbs-up (`?likes=true`) | UpdateUserRating | **10** | true (unchanged) |
| numeric 10 | UpdateUserData | 10 | true |
| thumbs-down (`?likes=false`) | UpdateUserRating | **1** | false |
| clear likes (`DELETE /UserItems/{id}/Rating`) | UpdateUserRating | null | null |
| numeric 6 | UpdateUserData | 6 | false (side effect) |
| numeric null | UpdateUserData | **6 (a null cannot clear it)** | false |
| favorite only | UpdateUserRating | 6 (unchanged) | false |

**Rating rule (adopted):**
- Numeric export only from `UpdateUserData` with a changed Rating.
- `UpdateUserRating` exports only an IsFavorite change.
- A thumbs value (10 or 1) never becomes an MP rating.
- A rating removal from Jellyfin is never exported, because the pinned client paths cannot clear a numeric rating,
  only a thumbs value.

**Two items with the same provider ids** (`Twin A` / `Twin B`, TMDB 550 + IMDb tt0137523), marking Twin B played:
- **Jellyfin:** separate user data. Twin B is played, Twin A is unchanged, even though both report the user-data key
  "550". One callback (Twin B).
- **Emby:** SHARED user data. Both report played/count 1, with TWO callbacks (Twin B, then Twin A, both
  `TogglePlayed`).
- **Mapping input** (as amended in the plan, A-S8):
  - Exports are deduplicated per (linked user, EXACT MP target, durable action). The target is a movie, or a show +
    its exact episode identity, so alias callbacks for the same target collapse while different episodes and play
    sessions stay separate.
  - MP → server applications target one item per shared user-data group on Emby and every item on Jellyfin.
  - Resume goes only to an exact item/version whose user data is isolated (see below: not an Emby multi-copy group).

**Shared user data on Emby covers EVERY field**, through the plugin's own `SaveUserData` path (spike route
`SharedKey`). A write on Twin A of PlaybackPositionTicks (10 min, then 0), IsFavorite (true, then false) or Rating
(7.5, then null) read back IDENTICALLY on Twin B every time.

**Input:** on Emby there is NO version isolation for items that share provider ids. A resume position written to one
copy is every copy's position. So resume OUT to a title with more than one copy in a shared-key group is UNSUPPORTED
(reported); single-copy titles are fine. Any write must treat every copy in the group as affected, including for the
active-playback check.

## D2: the package smoke (Oct 31, tools/package.py development packages, Jellyfin 12.4 and Emby 4.9.1.90)
What it proves: the packages' structure, that each server loads them, the local installer, the pages in a real browser and
the rollback order. NOT production hosting, the production OAuth registration or servers beyond the pinned ones.
- **Reproducible.** `tools/package.py build` published each host twice from fresh source copies in different folders; every
  shipped DLL was identical (after `-p:PathMap=<copy>=/_/`: a copy without git metadata otherwise embeds its own path). A
  separate later run gave the same hashes. Jellyfin's zip holds exactly the six DLLs; Emby ships one DLL.
- **Jellyfin from its repository.** The development manifest and zip were served INSIDE the Jellyfin container's network
  namespace (a throwaway Caddy file server joined with `--network container:`, so the loopback address is Jellyfin's own;
  the host could not reach it), after the J3 manual install was moved aside. Adding the repository listed the plugin
  (7.0.0.0, targetAbi 12.4.0.0, the zip's MD5), the catalog install wrote `plugins/Movie Paradise_7.0.0.0` with the six
  DLLs and a generated meta.json (Jellyfin's default for a repository install: `autoUpdate: true`), and after a restart all
  six assemblies loaded and the plugin was Active. The existing journal (plugins/MovieParadise.Jellyfin) was picked up.
- **Pages in a browser** (headless Chromium driven over the DevTools protocol, signed in through the servers' own sign-in):
  the Jellyfin dashboard page rendered the people, their links and switches. On Emby the person's page is reached from the
  user menu, App Settings, then "Movie Paradise" under their preferences (NOT directly in the user menu: the admin page and
  the guides said otherwise and were corrected), and it rendered the link state and the notes; the admin page ("Movie
  Paradise (server)") rendered everyone and the server settings. This closes the E3 "pages in a browser" item.
- **Rollback drill (Jellyfin):** pause sync for the linked person (its switch), uninstall, restart: the plugin is not loaded
  (its API answers 404) and the journal is byte-identical with the same row counts. **Emby:** stop, remove the DLL, start:
  not loaded, journal byte-identical.
- **Found and fixed: a start that throws stopped the whole Jellyfin server.** Putting the J3-era build back over the
  journal the new build had migrated (schema 7 > 5) made the plugin's `StartAsync` throw "the plugin's database is at version
  7, newer than this plugin (5)", and an exception from a hosted service's start ends the Jellyfin host ("Hosting failed to
  start"). Now the start is caught: logged, `StartupFailure` kept, the status answers 200 with the reason and the page shows
  "Movie Paradise could not start: ... The server runs on without it." Verified live with the fixed build and a journal set
  to schema 99: Jellyfin completed its startup and the page showed the reason; with the real journal restored the plugin ran
  again. Emby already caught start errors but its pages then said "starting" forever: they now show the reason too.
