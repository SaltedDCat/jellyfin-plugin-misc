# SaltedDCat Scan Monitor

Shows live library scans, metadata refreshes, and Trickplay generation in **Dashboard → Scan Monitor**. [Install the plugin](../README.md#installation), then start a scan or refresh to see activity.

- View task progress, active items, elapsed time, item changes, and relevant logs. Filter by library, event, or keyword. Trickplay monitoring shows the active video and elapsed time during frame extraction.
- Administrators using Jellyfin’s server-hosted web client see a progress ring around their avatar during library scans. Toggle it in plugin settings and reload the client after updating the plugin.
- Monitor history is kept in memory and clears on restart. The default limit is 2,000 entries.

The `/ScanMonitor/AvatarProgress`, `/ScanMonitor/Snapshot`, `/ScanMonitor/Events` (SSE), and `POST /ScanMonitor/Clear` endpoints require administrator access.
