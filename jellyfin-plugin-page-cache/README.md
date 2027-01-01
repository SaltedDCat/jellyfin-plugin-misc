# SaltedDCat Page Cache

Provides media and per-user version counters to a version-aware Jellyfin Web client. [Install the plugin](../README.md#installation) and use a client that supports the protocol.

- Authenticated GET requests with `dcatPageVersion=1` on supported endpoints can return an envelope with the original JSON in `Data` and version metadata in `PageVersion`. Clients must also accept the original response format.
- `PageVersion` includes protocol 1, a process epoch, library and per-user revision counters, and item-level `Details` and `Children` counters. Episode updates also advance the parent season and series children counters.
- Opted-in devices receive batched deltas in `LibraryChanged.Data.PageVersion` over Jellyfin’s WebSocket. Clients revalidate after startup, reconnect, or an unknown version. The server keeps counters in memory.
