# Third-party notices

The packages contain only this project's own code. Every library below is referenced when the plugins are built and is
supplied at run time by the media server or its .NET runtime; none of it is copied into a package (the packager refuses
any file outside each host's allowlist).

| Library | Used by | License | In a package? |
|---|---|---|---|
| Jellyfin 12.4.0 (Jellyfin.Controller, Jellyfin.Model, Jellyfin.Common, Jellyfin.Data, Jellyfin.Database.Implementations) | the Jellyfin plugin | GPL-3.0-only (their package metadata) | no, the Jellyfin server supplies them |
| Microsoft.Data.Sqlite.Core 10.0.14 | the Jellyfin plugin | MIT (.NET Foundation) | no, the Jellyfin server supplies it |
| SQLitePCLRaw 2.1.13 and the native SQLite library (used by Microsoft.Data.Sqlite) | the Jellyfin plugin | Apache-2.0; SQLite is public domain | no, the Jellyfin server supplies them |
| MediaBrowser.Server.Core 4.9.1.90 (the Emby SDK) | the Emby plugin | not stated in its package metadata (copyright Emby) | no, the Emby server supplies it |
| SQLitePCL.pretty, SQLitePCLRawEx.core (Emby's builds) | the Emby plugin | not established from the files we have | no, the Emby server supplies them |
| System.Text.Json, System.Memory | both plugins | MIT (.NET Foundation) | no, the server's .NET runtime supplies them |

## The Jellyfin package and the GPL

The Jellyfin plugin is built against Jellyfin's libraries, which are licensed GPL-3.0-only. The Jellyfin package
(`movieparadise-jellyfin_<version>.zip`) is therefore distributed under the GNU General Public License, version 3: its
text is `licenses/GPL-3.0.txt` here and `GPL-3.0.txt` inside the package. Its corresponding source is listed in the
package's `SOURCE.md` (inside the zip and beside it on the download site), all public:

- this repository at the commit the package was built from, including the script that builds it (`tools/package.py`);
- Jellyfin at commit 83d0d0e7f76e23e2e085c8ff67d28b772d35967d (https://github.com/jellyfin/jellyfin), the commit the
  Jellyfin 12.4.0 packages name as their source;
- Microsoft.Data.Sqlite 10.0.14 at commit 0427b9abbead3fa64c6655eb4290c537397131fa of https://github.com/dotnet/dotnet,
  the commit its package names;
- SQLitePCLRaw 2.1.13 at commit 0873d14f6dcb3a8537444679468499ab9f5a782a of https://github.com/ericsink/SQLitePCL.raw
  (see below for how that commit was established).

The plugin's other direct references are the .NET 10 runtime and the ASP.NET Core shared framework the server runs on
(System Libraries in the GPL's terms). The packager reads every assembly the Jellyfin DLLs reference directly at each
build and refuses one that is neither ours, nor part of those frameworks, nor in this list; it also checks that the
restored packages name the commits above (`tools/package.py`, `JELLYFIN_REQUIRED_SOURCES`).

### The libraries those need in turn

The libraries above need others, which the Jellyfin server also supplies. Their sources are part of the package's
source directions too:

| Library | Needed by | License | Source |
|---|---|---|---|
| Jellyfin.Extensions, Jellyfin.Naming, Jellyfin.MediaEncoding.Keyframes 12.4.0 | the Jellyfin libraries above | GPL-3.0-only | https://github.com/jellyfin/jellyfin at 83d0d0e7f76e23e2e085c8ff67d28b772d35967d |
| Entity Framework Core 10.0.14 (Microsoft.EntityFrameworkCore, .Abstractions, .Analyzers, .Relational) | Jellyfin.Database.Implementations | MIT | https://github.com/dotnet/dotnet at 0427b9abbead3fa64c6655eb4290c537397131fa |
| Polly 8.7.0 (Polly, Polly.Core) | Jellyfin.Database.Implementations | BSD-3-Clause | https://github.com/App-vNext/Polly at a824c6b9258daa2879b8fa2ea768bf06bd5e6cf0 |
| Diacritics 4.1.8 | Jellyfin.Extensions | MIT | https://github.com/thomasgalliker/Diacritics.NET at 574dc15fe66cf1706bc3d9ccb17b6ef4a25f5583 |
| ICU4N 60.1.0-alpha.356 (ICU4N, ICU4N.Transliterator) | Jellyfin.Extensions | Apache-2.0 | https://github.com/NightOwl888/ICU4N at 24cbe1cab43a16f1020488e766976edae4d5d238 |
| J2N 2.0.0 | ICU4N | Apache-2.0 | https://github.com/NightOwl888/J2N at ca530a621b935deeb854593acba0ebd103ceb35e |
| NEbml 1.1.0.5 | Jellyfin.MediaEncoding.Keyframes | MIT | https://github.com/OlegZee/NEbml at 888179c0d146a0e292100babec3b9fba4427bc5e |
| SQLitePCLRaw 2.1.13 | Microsoft.Data.Sqlite | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw at 0873d14f6dcb3a8537444679468499ab9f5a782a |
| SQLite 3.53.3 (the native library SQLitePCLRaw loads) | SQLitePCLRaw | public domain | https://sqlite.org/src/info/d4c0e51e4aeb96955b99185ab9cde75c339e2c29c3f3f12428d364a10d782c62 |
| Microsoft.Bcl.AsyncInterfaces 8.0.0 | the portable System.Text.Json our libraries are built against (.NET 10 has these types in the runtime) | MIT | https://github.com/dotnet/runtime at 5535e31a712343a63f5d7d796cd874e563e5ac14 |

How the list is kept complete: at every build the packager reads what the restore of the Jellyfin plugin and of the
projects it references resolved (`restored_packages`, `check_source_chain`). Every package must be in
`JELLYFIN_REQUIRED_SOURCES`, or bring only assemblies of the .NET 10 runtime and the ASP.NET Core shared framework
(and nothing native), or be one of the two build-only packages the packager names, which bring nothing to load
(NETStandard.Library 2.0.3 and Microsoft.NETCore.Platforms 1.1.0). A package outside those three, another version of a
listed one, or an entry the build no longer restores stops the build. Each listed package's own metadata must name the
commit given here.

Two sources are not named by a package and were established otherwise:

- **SQLitePCLRaw 2.1.13.** Its packages name the repository but no commit, and the repository has no 2.1.13 tag. The
  commit is the one on its `maint_21` branch whose message ends "Update version number to 2.1.13.", made on
  2026-08-13, the day the 2.1.13 packages were published; its parent is the commit tagged v2.1.12 and the next commit
  on the branch is 2.1.14. The packager accepts this package only while its metadata names that repository and no other commit.
- **SQLite.** Jellyfin 12.4 reports SQLite 3.53.3 (docs/compatibility.md). The check-in is the one the `e_sqlite3`
  library inside SQLitePCLRaw.lib.e_sqlite3 2.1.13 gives as its source ("2026-06-26 20:14:12 d4c0e51e..."); that
  package is built with https://github.com/ericsink/cb. A test compares the two when the package is restored.

This project's own source code stays available under the MIT License (`LICENSE`); the GPL governs the Jellyfin package
as distributed. The Emby package neither includes nor is built against GPL code.
