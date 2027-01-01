# SaltedDCat WebDAV Proxy

Exposes an upstream WebDAV server under Jellyfin’s origin at `/WebDavProxy/<route-name>/`, avoiding cross-origin requests from Jellyfin Web.

1. [Install the plugin](../README.md#installation).
2. In **Dashboard → Plugins → SaltedDCat WebDAV Proxy**, add a route name and an upstream URL such as `https://dav.example.com/dav/`.
3. Keep **Passthrough** to forward client credentials, or use **Managed Credentials (Mode C)** to supply upstream credentials on the server. Set the optional proxy Basic Auth secret to require credentials from the client in managed mode.
4. Click **Test Connection**, then use the same-origin URL shown in the settings as your client’s WebDAV URL.

The proxy supports WebDAV methods including `PROPFIND`, `COPY`, `MOVE`, and `LOCK`. It rewrites same-origin `PROPFIND` links and `COPY`/`MOVE` destinations and blocks cross-origin redirects.
