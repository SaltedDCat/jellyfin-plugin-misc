# SaltedDCat Page Cache

Jellyfin 12.1–12.4 plugin for the version-aware Jellyfin Web client. Install from the SaltedDCat plugin catalog and restart Jellyfin. The plugin keeps counters in memory. It does not store media responses on the server.

## Protocol

An authenticated GET with `dcatPageVersion=1` on a supported media endpoint returns an envelope containing the original JSON in `Data` and a `PageVersion` object. Clients must also accept the original response when the plugin is unavailable, the endpoint is unsupported, the requested user differs, or data changed during the query. Other requests retain the original API format.

- `Protocol` is 1. `Revision` contains an opaque process `Epoch`, a library counter, a per-user data counter, and a per-user access counter. A restart or index rollover changes the epoch.
- `Items` maps IDs in the result to `Details` and `Children` counters. Episode and season entries include references to their parent versions. A changed episode advances its season and series children counters. Virtual collections, searches and other cross-library results use the full revision.
- The server sends batched version changes over the existing WebSocket in `LibraryChanged.Data.PageVersion` for opted-in devices. The standard change arrays are empty on these supplemental notices. Deltas cover up to 2,048 recently observed targets on each device. An unknown version requires conservative revalidation.
- The client checks versions on the first authenticated browse after startup or reconnect. The normal browser cache and versioned artwork URLs handle images. Playback and write operations remain live.

## Local verification

Run `dotnet run --project tests/Tests.csproj -c Release` with the .NET 10 SDK. For a release, use the repository packaging workflow with slug `page-cache`. Test with a separate library, open a series and its episodes twice, then add or move an episode and verify the next navigation shows the updated list. The refresh button requests the current page again.
