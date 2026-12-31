# Jellyfin Plugin Misc

A monorepo containing multiple plugins for Jellyfin Server 12.1–12.4:

- [SaltedDCat Metadata Organizer](jellyfin-plugin-metadata-organizer/README.md) (`metadata-organizer`): Organizes video JPG, NFO, and Trickplay files into subdirectories per library.
- [SaltedDCat Modern Search](jellyfin-plugin-modern-search/README.md) (`modern-search`): Multilingual title search supporting Simplified/Traditional Chinese, Pinyin, mixed Pinyin, and out-of-order keywords.
- [SaltedDCat Msg Pusher](jellyfin-plugin-msg-pusher/README.md) (`msg-pusher`): Pushes new dashboard warnings via ServerChan Max.
- [SaltedDCat Multi Source](jellyfin-plugin-multi-source/README.md) (`multi-source`): Provides multiple mirror playback sources per video version via `.nstrm` sidecar files, with a dedicated Source selector decoupled from Version in Jellyfin Web.
- [SaltedDCat No Person Avatar](jellyfin-plugin-no-person-avatar/README.md) (`no-person-avatar`): Prevents Jellyfin from saving person avatars, with a toggleable settings page and one-click cleanup for existing images.
- [SaltedDCat Page Cache](jellyfin-plugin-page-cache/README.md) (`page-cache`): Supplies version information for media cards, child lists and user data to the version-aware Jellyfin Web client.
- [SaltedDCat Scan Monitor](jellyfin-plugin-scan-monitor/README.md) (`scan-monitor`): Displays real-time library scan and refresh details via official events, log capture, and SSE.
- [SaltedDCat WebDAV Proxy](jellyfin-plugin-webdav-proxy/README.md) (`webdav-proxy`): Reverse-proxies WebDAV under a same-origin Jellyfin path to eliminate repeated cross-origin CORS preflights, supporting managed credentials (Mode C) and full WebDAV methods.

## Plugin Repository URL

Add this URL under **Dashboard → Plugins → Repositories**:

```text
https://github.com/SaltedDCat/jellyfin-plugin-misc/releases/latest/download/manifest.json
```

## On-Demand Build and Release

After pushing to the `main` branch, GitHub Actions automatically scans plugin directories that contain both `VERSION` and `release.json`:

- Each plugin's release tag follows `<slug>-v<VERSION>` (for example, `metadata-organizer-v0.0.11`, `modern-search-v1.0.0.3`).
- Only plugins without an existing non-draft release for their current version are built and published (plugins whose `VERSION` has not changed are skipped).
- After each release finishes, `manifest.json` merges the new version by `guid` into the existing manifest while retaining historical versions (newest first), and uploads it to the latest release.
- You can use `workflow_dispatch` to manually specify a single `plugin`, set `force` to rebuild, or check `rebuild_manifest` to rebuild `manifest.json` from `manifest-entry.json` across all non-draft releases.
