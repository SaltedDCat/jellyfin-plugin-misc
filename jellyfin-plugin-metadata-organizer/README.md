# SaltedDCat Metadata Organizer

Stores video NFOs and JPEG artwork in `metadata/` and Trickplay tiles in `trickplay/` beside the media. Shows, seasons, and collections keep Jellyfin’s default layout.

1. [Install the plugin](../README.md#installation).
2. In **Dashboard → Libraries → Manage Library**, enable **Save artwork into media folders**, **Save trickplay images next to media**, and **Save video metadata in subdirectories**. The last option is off by default and requires the first two.
3. Run **Migrate media metadata to subdirectories** under **Dashboard → Scheduled Tasks → SaltedDCat Metadata Organizer** to reorganize existing files. Jellyfin needs read and write access to the media folders.

Migration handles each video version separately. Valid NFOs beside the video take precedence. Conflicting artwork or Trickplay tiles are kept and logged. Existing organized files stay readable if you disable the library option.

For local `.strm` files, the plugin can register existing preview tiles from `trickplay/<filename>.trickplay/` or `<filename>.trickplay/`. **Backfill STRM trickplay previews** runs daily at 04:00 server time and can also be run manually.
