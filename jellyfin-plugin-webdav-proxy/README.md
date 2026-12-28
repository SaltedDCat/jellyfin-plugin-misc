# SaltedDCat WebDAV Proxy

A lightweight reverse proxy that exposes external WebDAV services (such as danmaku JSON or config storage) under Jellyfin's same-origin path `/WebDavProxy/<route-name>/`, eliminating repeated cross-origin CORS `OPTIONS` preflight requests.

## Features

- **Zero Third-Party Dependencies**: Built directly on ASP.NET Core middleware plus a singleton `SocketsHttpHandler` connection pool for streaming passthrough, bypassing MVC.
- **Dual Credential Modes**:
  - **Passthrough Mode** (default): Forwards client `Authorization` and upstream `WWW-Authenticate` headers as-is without storing passwords.
  - **Managed Credentials (Mode C)**: Optionally validates a proxy Basic Auth secret supplied by the client (leave empty to skip validation), strips the client `Authorization` header upon success, injects the real upstream WebDAV credentials, and strips upstream `WWW-Authenticate`. Frontend code does not need changes or access to real credentials.
- **Full WebDAV Methods**: `GET`, `HEAD`, `OPTIONS`, `PUT`, `POST`, `DELETE`, `PATCH`, `PROPFIND`, `PROPPATCH`, `MKCOL`, `COPY`, `MOVE`, `LOCK`, `UNLOCK`, `REPORT`, `MKCALENDAR`, `SEARCH`, `ORDERPATCH`.
- **Same-Origin Redirect Handling**: Blocks cross-origin redirects (returns `502`); automatically follows same-origin redirects for `GET`/`HEAD` (up to 5 hops); rewrites same-origin `Location` headers for other methods back to `/WebDavProxy/<route-name>/...`.
- **PROPFIND `<href>` Rewriting**: Automatically rewrites same-origin `<href>` entries in `207 Multi-Status` XML back to proxy paths (omits `Accept-Encoding` on `PROPFIND` requests to receive uncompressed XML, while preserving `Accept-Encoding` / `Content-Encoding` on all other requests).
- **`Destination` Header Rewriting**: Automatically maps `Destination` on `MOVE`/`COPY` requests back to the upstream URL and rejects cross-route/cross-origin targets.
- **Security Boundaries**: Proxies only explicitly configured routes; blocks `..`, `\`, and `\0` path traversal; strips `Cookie`, `Set-Cookie`, `Origin`, `Referer`, `X-Emby-Token`, and `X-MediaBrowser-Token`.

## Configuration

After installing and restarting Jellyfin, go to **Dashboard → Plugins → SaltedDCat WebDAV Proxy**:

1. Add a route with a route name (e.g. `danmaku`) and upstream WebDAV URL (e.g. `https://dav.example.com/dav/`).
2. Optionally enable **Managed Credentials (Mode C)** and enter the proxy access secret (optional) along with the real upstream credentials.
3. Click **Test Connection** to verify upstream reachability and `DAV` / `Allow` support.
4. Set your frontend or danmaku plugin's WebDAV URL to the same-origin address shown on the page:
   `https://<your-jellyfin-domain>/WebDavProxy/danmaku/`
