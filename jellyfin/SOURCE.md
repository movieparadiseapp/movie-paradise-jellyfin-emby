# Source code

Movie Paradise for Jellyfin 7.0.0. Release build.

Because the plugin is built against Jellyfin's GPL-3.0-only libraries, this package is distributed under the GNU
General Public License, version 3 (GPL-3.0.txt). Its corresponding source, all public and kept available for as
long as this package is offered:

- This plugin, including the script that builds this package (tools/package.py):
  https://github.com/movieparadiseapp/movie-paradise-jellyfin-emby/tree/8e158da55e247712227ce7beac4cf154438b8313

The libraries it references directly are not included here (your Jellyfin server supplies them). Their sources:

- Jellyfin 12.4.0 (Jellyfin.Controller, Jellyfin.Model, Jellyfin.Common, Jellyfin.Data, Jellyfin.Database.Implementations), GPL-3.0-only: https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d
- Microsoft.Data.Sqlite 10.0.14, MIT: https://github.com/dotnet/dotnet/tree/0427b9abbead3fa64c6655eb4290c537397131fa

The libraries those need in turn, also supplied by the server:

- Jellyfin 12.4.0, the libraries the ones above need (Jellyfin.Extensions, Jellyfin.Naming, Jellyfin.MediaEncoding.Keyframes), GPL-3.0-only: https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d
- Entity Framework Core 10.0.14 (needed by Jellyfin.Database.Implementations), MIT: https://github.com/dotnet/dotnet/tree/0427b9abbead3fa64c6655eb4290c537397131fa
- Polly 8.7.0 (Polly, Polly.Core; needed by Jellyfin.Database.Implementations), BSD-3-Clause: https://github.com/App-vNext/Polly/tree/a824c6b9258daa2879b8fa2ea768bf06bd5e6cf0
- Diacritics 4.1.8 (needed by Jellyfin.Extensions), MIT: https://github.com/thomasgalliker/Diacritics.NET/tree/574dc15fe66cf1706bc3d9ccb17b6ef4a25f5583
- ICU4N 60.1.0-alpha.356 (ICU4N, ICU4N.Transliterator; needed by Jellyfin.Extensions), Apache-2.0: https://github.com/NightOwl888/ICU4N/tree/24cbe1cab43a16f1020488e766976edae4d5d238
- J2N 2.0.0 (needed by ICU4N), Apache-2.0: https://github.com/NightOwl888/J2N/tree/ca530a621b935deeb854593acba0ebd103ceb35e
- NEbml 1.1.0.5 (needed by Jellyfin.MediaEncoding.Keyframes), MIT: https://github.com/OlegZee/NEbml/tree/888179c0d146a0e292100babec3b9fba4427bc5e
- SQLitePCLRaw 2.1.13 (needed by Microsoft.Data.Sqlite), Apache-2.0: https://github.com/ericsink/SQLitePCL.raw/tree/0873d14f6dcb3a8537444679468499ab9f5a782a (its packages name the repository but no commit, and the repository has no 2.1.13 tag: this is the commit of its maint_21 branch that sets the version to 2.1.13, made on 2026-08-13, the day the packages were published)
- SQLite 3.53.3 (the native library SQLitePCLRaw loads on Jellyfin 12.4), public domain: https://sqlite.org/src/info/d4c0e51e4aeb96955b99185ab9cde75c339e2c29c3f3f12428d364a10d782c62 (the check-in the e_sqlite3 library of SQLitePCLRaw.lib.e_sqlite3 2.1.13 reports as its source; that package is built with https://github.com/ericsink/cb)
- Microsoft.Bcl.AsyncInterfaces 8.0.0 (a build-time dependency of the portable System.Text.Json; on .NET 10 the runtime has these types), MIT: https://github.com/dotnet/runtime/tree/5535e31a712343a63f5d7d796cd874e563e5ac14

Everything else the plugin or these libraries reference is part of the .NET 10 runtime and the ASP.NET Core
shared framework the server runs on (System Libraries in the GPL's terms). The packager checks this list against
what the build restores, every time. The project's own source code is also available under the MIT License
(LICENSE).
THIRD-PARTY-NOTICES.md lists every library the plugins use.
