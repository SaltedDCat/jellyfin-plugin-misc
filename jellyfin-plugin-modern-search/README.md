# SaltedDCat Modern Search

A local search plugin for Jellyfin Server 12.1–12.4, built with .NET 10 and Jellyfin's `IExternalSearchProvider`. Once installed and restarted, clients using `/Search/Hints` and `/Items?SearchTerm=…` work directly. Built-in server search remains active: Jellyfin handles fallback when the index is not ready, enhanced search is disabled, a query exceeds 128 characters, or no enhanced results are found.

## Search Examples

| Input | Matched Title | Match Basis |
| --- | --- | --- |
| `進擊的巨人`, `进击巨人` | 进击的巨人 | Traditional/Simplified conversion, skipped characters |
| `jinjidejuren`, `jjdjr`, `进击djr` | 进击的巨人 | Full Pinyin, initials, mixed Pinyin |
| `LL`, `ld`, `dq`, `lldq` | 流浪地球 | Two or more consecutive Pinyin initials, case-insensitive |
| `巨人 进击` | 进击的巨人 | Space-separated out-of-order keywords |
| `鬼滅zr` | 鬼灭之刃 | Traditional Chinese plus initials |
| `進撃の巨人` | 进击的巨人 | Original Japanese title in the library |
| `spyfamily` | 间谍过家家 | Original title SPY×FAMILY |
| `LEON` | Léon | Case and Latin diacritics |

Search covers each media item's existing title and original title. Exact full-title matches rank highest, followed by prefixes, contiguous substrings, Pinyin, keyword combinations, and skipped characters. When "Pinyin and initials" is enabled, initial matching starts at two characters and ranks exact matches, prefixes, and other contiguous substrings in that order. Chinese characters are converted individually with a small set of polyphone rules. Regional titles, Japanese romaji, Korean choseong, and homophone correction are deferred to future versions. Web clients that implement their own extra Pinyin matching will still supplement results using client-side logic.

## Installation and Management

1. Extract `dist/ModernSearch.zip` into a dedicated subdirectory inside the Jellyfin plugins folder so the DLL sits at the root of that subdirectory. You can also install via a Jellyfin plugin repository.
2. Restart Jellyfin. Open **SaltedDCat Modern Search** in the Dashboard plugins list and wait for the index to become ready.
3. Toggle enhanced search, Pinyin, and fuzzy matching independently, or trigger a manual index rebuild. To revert to built-in search, turn off "Enable enhanced search" and save.

The plugin maintains `modern-search-v1.db` in the server data directory, containing titles, original titles, and search keys across all libraries. Protect this file at the same access level as your library data. A single background task writes to the index, reconciles existing data on startup, coalesces add/update/remove events at runtime, and re-reconciles every six hours. During rebuilds, queries continue reading from the last successfully published in-memory snapshot. Title matching runs in memory and passes candidates in score-ordered batches to Jellyfin to enforce user permissions and directory scopes before truncating results. Original media metadata is never modified.

## HTTP API

Uses standard Jellyfin authentication. Everyday clients should prefer the native search endpoints.

| Method | Path | Description |
| --- | --- | --- |
| GET | `/ModernSearch/Search?q=jjdjr&type=Series&limit=10` | Searches as the current user, with optional `parentId` and single `type`. Defaults to 20 items, capped at 100; counts reflect the candidate window |
| GET | `/ModernSearch/Lyrics/{itemId}` | Downloads the source LRC file for a track by Jellyfin ID as `text/plain`, preserving filename, encoding, and line endings |
| GET | `/ModernSearch/Status` | Admin endpoint showing enabled state, indexed count, sync status, and last-sync Unix timestamp |
| POST | `/ModernSearch/Rebuild` | Admin endpoint queuing a background rebuild; returns 202 on success |

Use `Items[].Id` returned by `/ModernSearch/Search?q=<song-title>&type=Audio` as `itemId`. The lyrics endpoint first returns the first readable LRC associated with the track in Jellyfin, then falls back to a matching `.lrc` file in the track's directory. It returns 404 if the track does not exist, the user lacks access, or no readable LRC is available.

## Build and Verification

Requires the .NET 10 SDK, Bash, `flock`, and `zip`. On Linux, run from the repository root:

```sh
dotnet restore tests/Tests.csproj --locked-mode
bash scripts/build.sh
```

The script holds `/tmp/jellyfin-plugin-modern-search.lock`, builds Release, runs matching-rule and SQLite persistence regression checks, generates the ZIP, and prints its SHA-256 checksum. Jellyfin and SQLite runtime libraries are provided by the target server.

For live verification, test the examples in the table via both native search hints and full search requests. Check merged TV series views, unrelated music libraries, type filters, and restricted users to ensure hidden items do not occupy visible result slots. Re-check status and the same queries after rebuilding. Production testing does not require adding or removing media.

## Dictionary Sources

- [OpenCC 1.1.9 TSCharacters.txt](https://github.com/BYVoid/OpenCC/blob/ver.1.1.9/data/dictionary/TSCharacters.txt) for character-by-character folding, picking the first entry when multiple mappings exist. License: [LICENSE-OpenCC](src/Data/LICENSE-OpenCC).
- [pinyin-pro 3.29.5](https://github.com/zh-lx/pinyin-pro) for Mandarin readings. License: [LICENSE-pinyin-pro](src/Data/LICENSE-pinyin-pro). Run `node scripts/pinyin.cjs /absolute/path/to/node_modules/pinyin-pro` with Node.js to regenerate the character table. Normal builds use the checked-in data directly.
