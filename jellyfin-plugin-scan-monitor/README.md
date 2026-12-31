# SaltedDCat Scan Monitor

For Jellyfin Server 12.1–12.4. Uses pure official public APIs and log capture (zero-intrusion Approach A) to display real-time progress, item change results, and relevant warning/error logs over SSE during library scans and manual refreshes.

## Features

- **Avatar progress**: Administrators using the server-hosted Jellyfin Web client see a theme-aware progress ring during library scans. Toggle it in Scan Monitor settings (enabled by default). Reload the web client after updating the plugin.
- **Scan Task Overview**: Displays real-time status, percentage progress, running/last-completed timestamps, and latest error details for the global `RefreshLibrary` scan task.
- **Active Refreshes**: Subscribes to `IProviderManager.RefreshStarted` / `RefreshProgress` / `RefreshCompleted` to show items currently refreshing, their library, path, percentage progress, and live elapsed time (yellow after 10 minutes, red after 30 minutes).
- **Change Results and Filtering**: Subscribes to `ILibraryManager.ItemAdded` / `ItemUpdated` / `ItemRemoved`, with filters by event type (Added/Updated/Removed/Refresh start & end/Warnings or errors only), library, and keyword.
- **Alert Log Capture**: Captures Warning / Error logs related to library scanning, metadata scraping, and ffprobe via `ILoggerProvider` and tailing `IApplicationPaths.LogDirectoryPath` (skips historical logs on startup, handles daily rotation, truncation, and 2-second deduplication).
- **Log Shortcuts**: Click the warning or error count to open the log tab for that level across all libraries. This clears the library and keyword filters.
- **Dedicated Monitor Page and SSE**: View live monitoring under **Dashboard → Plugins → SaltedDCat Scan Monitor** (or the sidebar menu), with pause/resume live updates, clear records, and configurable max in-memory entries.

## Installation and Usage

1. Extract the release archive into a dedicated subdirectory under the Jellyfin plugins folder and restart Jellyfin.
2. Open **Dashboard → Scan Monitor** and trigger "Scan All Libraries" or manually refresh a library/item to see live processing events.
3. The API endpoints `GET /ScanMonitor/AvatarProgress`, `GET /ScanMonitor/Snapshot`, `GET /ScanMonitor/Events` (SSE), and `POST /ScanMonitor/Clear` all require administrator privileges (`RequiresElevation`).

## Notes and Limitations

- This plugin uses a zero-intrusion approach (official events + log capture) without Harmony hooks, keeping Jellyfin upgrade maintenance minimal.
- `ItemAdded` / `ItemUpdated` fire after item processing completes; if a file stalls internally during ffprobe or network scraping without emitting `RefreshProgress`, the plugin cannot display the exact stalled filename directly. Use the "Warnings / Errors only" filter to inspect related logs.
- Events are stored solely in an in-memory ring buffer (default limit 2,000, configurable between 100 and 20,000) and cleared on restart.
