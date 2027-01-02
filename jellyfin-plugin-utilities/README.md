# SaltedDCat Utilities

Adds media artwork sync and person avatar management. Both features are enabled by default and can be configured independently under **Dashboard → Plugins → SaltedDCat Utilities**.

[Install the plugin](../README.md#installation). If upgrading from No Person Avatar, back up its configuration and replace the old package with Utilities. The plugin retains the same ID, configuration, and avatar API.

## Artwork sync

In a compatible Android client, open **Downloads & Cache** to sync artwork for movies, TV, music, books, and collections. Photos, person avatars, and chapter previews use the normal browsing cache.

Authenticated clients can use `GET /Utilities/ImageSync/Status`, `GET /Utilities/ImageSync/Manifest`, and `GET /Utilities/ImageSync/Changes?since=<version>&scope=<scope>`. Pass the returned `page` token for subsequent pages. Each item carries its full current image set. An empty set removes its cached images. Save the version after processing all pages. On HTTP 409, restart expired pagination or reconcile with a fresh manifest if the scope changed or the saved version falls outside the 90-day change window.

### Background prewarming

Enable **Prewarm synced artwork in background** on the plugin configuration page to prewarm artwork for registered Android display profiles. The plugin processes additions and changes during media library scans and runs another pass when a scan finishes. The **Prewarm existing media artwork** scheduled task fills in older artwork. It runs daily at 03:00 by default and can also be started manually. Changes take priority over the older artwork.

Prewarmed files live in `utilities-image-sync` under Jellyfin’s configured transcoding directory and expire through its normal transcoding cleanup. The plugin page reports the staged file count, size, and latest write time. Android keeps using the standard image endpoints and starts downloading immediately.

## Person avatars

The avatar setting blocks remote person artwork discovery, downloads, and saves. View avatar counts and disk usage in the settings, or run the cleanup to clear person image records and delete avatar files under `metadata/People`. Cleanup preserves files such as `person.nfo`.

Administrators can use `GET /NoPersonAvatar/Stats` and `POST /NoPersonAvatar/Cleanup`.
