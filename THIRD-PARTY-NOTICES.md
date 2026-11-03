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
- SQLitePCLRaw at https://github.com/ericsink/SQLitePCL.raw (its 2.1.13 packages name no commit, and the repository has
  no 2.1.13 tag) and SQLite at https://sqlite.org/src.

The plugin's other direct references are the .NET 10 runtime and the ASP.NET Core shared framework the server runs on
(System Libraries in the GPL's terms). The packager reads every assembly the Jellyfin DLLs reference directly at each
build and refuses one that is neither ours, nor part of those frameworks, nor in this list; it also checks that the
restored packages name the commits above (`tools/package.py`, `JELLYFIN_REQUIRED_SOURCES`).

### Before the first binary release (open)

The list above covers the plugin's direct references only. Before any Jellyfin package is published, the
corresponding source of the rest of the chain must be identified, or a supported exemption documented: a pinned
revision or archive for SQLitePCLRaw 2.1.13 (its packages name no commit and the repository has no 2.1.13 tag) and for
the SQLite bundled with the server, and the sources of the Jellyfin packages' own dependencies (for example Polly 8.7.0,
required by Jellyfin.Database.Implementations). Until then `tools/package.py build --release` refuses; development
builds and this source repository are unaffected.

This project's own source code stays available under the MIT License (`LICENSE`); the GPL governs the Jellyfin package
as distributed. The Emby package neither includes nor is built against GPL code.
