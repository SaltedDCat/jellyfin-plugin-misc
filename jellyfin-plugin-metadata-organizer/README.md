# SaltedDCat Metadata Organizer

Organizes local video JPG, NFO, and Trickplay files for **Jellyfin Server 12.1–12.4**. Configured independently per library and disabled by default.

## Installation and Usage

In **Dashboard → Plugins → Repositories**, add the [SaltedDCat Metadata Organizer manifest URL](https://github.com/SaltedDCat/jellyfin-plugin-metadata-organizer/releases/latest/download/manifest.json). Then install **SaltedDCat Metadata Organizer** from the catalog and restart, or install manually with the steps below.

1. Extract `meta.json`, `Jellyfin.Plugin.MetadataOrganizer.dll`, and `runtime/` from the archive into `plugins/Metadata Organizer_0.0.11/` under your Jellyfin data directory, then restart the server.
2. In **Dashboard → Libraries → Manage Library**, first check **Save artwork into media folders** and **Save trickplay images next to media**, then check **Save video metadata in subdirectories**. Unchecking either prerequisite automatically unchecks the subdirectory option and takes effect after saving. On upgrade, legacy configurations missing these prerequisites stop writing to and migrating into subdirectories, while already-organized files remain readable. Once enabled, video NFOs, JPEG images, and generated Trickplay tiles are saved alongside the media. Whether Trickplay is extracted is still controlled by the library's extraction options.
3. In **Dashboard → Scheduled Tasks → SaltedDCat Metadata Organizer**, run **Migrate media metadata to subdirectories**. It can be run manually or scheduled with triggers. Logs report migrated, skipped, conflicted, and failed counts per video.

In libraries with subdirectory storage enabled, importing a local `.strm` file checks `trickplay/<filename>.trickplay/` and `<filename>.trickplay/` next to the media. If the item lacks a Trickplay index, the plugin registers the existing JPEG tiles to the current media source for seek-bar previews.

**Dashboard → Scheduled Tasks → SaltedDCat Metadata Organizer → Backfill STRM trickplay previews** registers previews for already-imported STRM files, useful when an item ID changes after replacing a media file or when tiles arrive after the STRM. By default it runs daily at 04:00 server local time, and can also be run manually or adjusted with custom triggers. The task only backfills STRM items missing an index and directly reuses tiles on disk. When used alongside STRM Trickplay, both ingestion and the scheduled task read the persistent index, and playback can still use tiles provided by STRM Trickplay.

```text
Show/
├── tvshow.nfo
├── poster.jpg
└── Season 01/
    ├── season.nfo
    ├── poster.jpg
    ├── Show S01E01.mkv
    ├── metadata/
    │   ├── Show S01E01.nfo
    │   └── Show S01E01-thumb.jpg
    └── trickplay/
        └── Show S01E01.trickplay/
            └── 320 - 10x10/
                └── 0.jpg
```

The migration task handles metadata next to videos as well as original JPEG images and Trickplay data registered internally to the video on the server. When a local NFO is missing, regular videos export one from the current item, while extra videos skip export and continue migrating images and Trickplay. Existing NFOs for extra videos are migrated as usual. Each file version of an episode is migrated independently, including episodes whose entire group is hidden in regular listings. NFOs next to the media take precedence: after validation, they overwrite the destination inside the subdirectory and Trickplay migration continues. When a standalone movie has both a matching-name NFO and `movie.nfo` with different contents, the matching-name NFO is used and both sources are kept. When JPEG or Trickplay contents conflict, both copies are kept and the exact paths are logged. If an original image is still referenced by other items, the source is kept. Shows, seasons, and collections continue to use Jellyfin's default layout.

Disabling the option for a library restores that library's original save settings for new writes. Already-organized files remain readable while the plugin is installed. The server process needs read and write permissions for directories included in migration.

## Building the Package

Using the .NET 10 SDK, point `JellyfinDir` to the **server assembly directory for 12.4 (or 12.1–12.4)** (`/jellyfin` in the official container image). The project references that version's server implementation directly and uses Lib.Harmony 2.4.2 to adapt path methods.

```sh
dotnet restore src/MetadataOrganizer.csproj
dotnet msbuild src/MetadataOrganizer.csproj -t:PackagePlugin -p:Configuration=Release -p:JellyfinDir=/path/to/jellyfin
```

The package is written to `src/bin/Release/net10.0/MetadataOrganizer-0.0.11.zip`. For offline builds, pass `-p:HarmonyDll=/path/to/net10.0/0Harmony.dll` during both restore and build. When upgrading Jellyfin, re-verify the server interfaces; the currently validated version range is 12.1–12.4.

## Releases

After pushing a version tag (for example `v0.0.11`), GitHub Actions builds against the official Jellyfin 12.4 assemblies and publishes the ZIP and `manifest.json` to the corresponding GitHub Release. Numeric version tags automatically determine the DLL and plugin manifest versions, and the subscription URL always points to the latest stable release. Other tags are packaged as prereleases using the version declared in source, with a standalone manifest attached to that release.

## Local Test Instance

Acceptance testing used the Compose configuration and synthetic media in `jellyfin-test/`, which is excluded from Git. The instance listens on port `18096`, and test credentials are stored in `jellyfin-test/test-login.json`. A separate database volume supports SQLite file locking, with a shutdown snapshot kept in `jellyfin-test/config/data/`. Manage the instance from the project root:

```sh
docker compose -p metadata-organizer-test -f jellyfin-test/compose.yaml up -d
docker compose -p metadata-organizer-test -f jellyfin-test/compose.yaml stop
```

Run `python3 tests/verify_instance.py` to re-check the test instance. The script reads library toggles, images, playlists, and tiles for each resolution, and compares SHA-256 checksums of the original show, season, and control-library files.
