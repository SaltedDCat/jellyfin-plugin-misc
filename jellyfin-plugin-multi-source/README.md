# SaltedDCat Multi Source

Adds mirror playback sources to each Jellyfin video version. Jellyfin Web shows a separate **Source** selector when the selected version has multiple sources. Mirrors reuse the primary source’s media stream information, external subtitles, chapter images, and Trickplay previews.

## Setup

1. [Install the plugin](../README.md#installation).
2. Place sidecar files next to each primary video. Jellyfin imports the primary video. The plugin matches sidecars using the longest filename prefix ending at a separator.

   ```text
   Movie - 1080p.mkv
   Movie - 1080p.115.nstrm
   Movie - 4K.mkv
   Movie - 4K.123.nstrm
   ```

   Primary `.strm` files are also supported, for example `Movie.115.strm` with `Movie.123.nstrm`.

3. Put one URL in each sidecar, or use JSON with `url` and optional `name`, `key`, `priority`, and `headers`.

   ```json
   {"url": "https://example.com/movie.mkv", "name": "115", "key": "115", "priority": 10}
   ```

## Configuration

Under **Dashboard → Plugins → SaltedDCat Multi Source**, configure sidecar suffixes, source labels and priorities, and whether Web remembers the preferred source. Default source policies are `PrimaryOnly`, `PriorityOrder`, and `LanPrimaryWanPriority`. Probing mirrors when the primary lacks stream information is off by default.

`WebAssetMode` defaults to `Auto` and loads the newer Jellyfin Web asset when available. `PreferWeb` prioritizes the web asset and `EmbeddedOnly` uses the bundled asset. `WebAssetOverridePath` accepts a local path, a path relative to Jellyfin Web, or a script URL.

The index updates after library changes and runs a full daily scan at 04:00 server time. Run a manual scan to apply sidecar changes immediately. Restrict access to the server data directory’s `multi-source/` folder, since the index can contain credentials.

## Diagnostics

`GET /MultiSource/Items/{itemId}` lists sources by version. Administrators can export index issues from plugin settings or call `GET /MultiSource/Admin/Diagnostics`.

Under `/MultiSource/Admin/Missing/`, use `POST Review` to verify missing records. `POST Migrate` previews the transfer of user history and supported collection or playlist references to a live movie with the same TMDb ID. Applying the migration requires `apply=true` and a verified database backup from the last two hours, supplied as the URL-encoded `backupDate`. Review the records again before calling `POST Remove` with the same backup check. Removal affects database records and version associations. Restart Jellyfin and run a full mirror scan afterward.
