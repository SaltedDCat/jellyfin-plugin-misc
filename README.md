# Jellyfin Plugin Misc

Plugins for Jellyfin Server 12.1–12.4.

- [SaltedDCat Image Language](jellyfin-plugin-image-language/README.md) (`image-language`): Configures preferred remote image languages per library, with original language and per-image-type overrides.
- [SaltedDCat Metadata Organizer](jellyfin-plugin-metadata-organizer/README.md) (`metadata-organizer`): Organizes video JPG, NFO, and Trickplay files into subdirectories per library.
- [SaltedDCat Modern Search](jellyfin-plugin-modern-search/README.md) (`modern-search`): Multilingual title search supporting Simplified/Traditional Chinese, Pinyin, mixed Pinyin, and out-of-order keywords.
- [SaltedDCat Msg Pusher](jellyfin-plugin-msg-pusher/README.md) (`msg-pusher`): Sends new dashboard alerts via ServerChan Max.
- [SaltedDCat Multi Source](jellyfin-plugin-multi-source/README.md) (`multi-source`): Provides multiple mirror playback sources per video version via `.nstrm` sidecar files, with a dedicated Source selector decoupled from Version in Jellyfin Web.
- [SaltedDCat Utilities](jellyfin-plugin-utilities/README.md) (`utilities`): Syncs versioned media artwork to Android and manages person avatar blocking and cleanup.
- [SaltedDCat Page Cache](jellyfin-plugin-page-cache/README.md) (`page-cache`): Supplies version information for media cards, child lists and user data to the version-aware Jellyfin Web client.
- [SaltedDCat Scan Monitor](jellyfin-plugin-scan-monitor/README.md) (`scan-monitor`): Monitors library scans, metadata refreshes, and Trickplay generation.
- [SaltedDCat WebDAV Proxy](jellyfin-plugin-webdav-proxy/README.md) (`webdav-proxy`): Reverse-proxies WebDAV under a same-origin Jellyfin path to eliminate repeated cross-origin CORS preflights, supporting managed credentials (Mode C) and full WebDAV methods.

## Installation

Add this URL under **Dashboard → Plugins → Repositories**:

```text
https://github.com/SaltedDCat/jellyfin-plugin-misc/releases/latest/download/manifest.json
```

Install the plugin from **Dashboard → Plugins → Catalog**, then restart Jellyfin. For manual installation, extract the release ZIP into a dedicated subdirectory of your Jellyfin data directory’s `plugins/` folder, then restart Jellyfin.
