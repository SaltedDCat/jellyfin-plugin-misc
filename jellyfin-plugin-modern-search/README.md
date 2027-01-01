# SaltedDCat Modern Search

Searches titles and original titles through Jellyfin’s native `/Search/Hints` and `/Items?SearchTerm=…` endpoints. It supports Simplified and Traditional Chinese, Pinyin, mixed Pinyin, out-of-order keywords, and Latin diacritics.

| Query | Example result |
| --- | --- |
| `進擊的巨人`, `jjdjr`, `进击djr`, `巨人 进击` | 进击的巨人 |
| `lldq` | 流浪地球 |
| `LEON` | Léon |

[Install the plugin](../README.md#installation), then open **Dashboard → Plugins → SaltedDCat Modern Search** to check index status, toggle matching options, or rebuild the index. Jellyfin falls back to built-in search when enhanced search is disabled or the index is unavailable, the query exceeds 128 characters, or enhanced search returns no results.

## API

All endpoints use Jellyfin authentication.

- `GET /ModernSearch/Search?q=jjdjr&type=Series&limit=10` searches as the current user. Optional filters include `parentId` and `type`. The default limit is 20 and the maximum is 100.
- `GET /ModernSearch/Lyrics/{itemId}` returns a track’s original LRC file when available. Use the track’s Jellyfin item ID.
- Administrators can check `GET /ModernSearch/Status` or queue a rebuild with `POST /ModernSearch/Rebuild`.

Dictionary data uses [OpenCC](src/Data/LICENSE-OpenCC) and [pinyin-pro](src/Data/LICENSE-pinyin-pro).
