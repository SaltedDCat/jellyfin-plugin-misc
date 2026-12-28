# SaltedDCat Msg Pusher

For Jellyfin Server 12.1–12.4. The plugin subscribes to new activity log entries and filters for records without an associated user (`hasUserId=false`) using the same criteria as Dashboard "Alerts", including routine notices such as "StrmTool was installed". User-linked activities such as playback are skipped.

## Configuration

1. Extract the release archive into a dedicated subdirectory under the Jellyfin plugins folder and restart Jellyfin.
2. Under **Dashboard → Plugins → SaltedDCat Msg Pusher**, enter your [ServerChan Max SendKey](https://doc.max.ft07.com/api/send/) (`scx-<digits>-<24 alphanumeric characters>`).
3. Leave the push domain empty to detect the UID automatically from the SendKey, or specify the dedicated domain matching your key (such as `123.max.ft07.com` or `https://123.max.ft07.com/v1/send`). Both test and automatic pushes use HTTPS.
4. Click **Test Push**. The plugin sends a real message using the key currently in the input box without requiring you to save or enable automatic pushing. The page displays the acceptance result and message ID or error reason; verify delivery on your receiving client.
5. Check **Push new dashboard alerts** and save. Disabled by default; takes effect immediately after saving.

The key is stored in plaintext in the Jellyfin plugin configuration, so protect your configuration directory and backups. The plugin sends the event title and server local time over HTTPS to ServerChan Max. Titles may contain plugin names, device names, or other server information.

## Delivery Behavior

Only new events occurring while the listener is running are processed; historical records are skipped on startup. The dashboard homepage shows only the four most recent alerts from the past seven days, while pushes are processed one by one. The in-memory queue holds up to 128 pending items; new messages are dropped when full. Send timeout is 10 seconds, failures are logged in the Jellyfin log, there are no automatic retries in this initial version, and the queue is cleared on restart.
