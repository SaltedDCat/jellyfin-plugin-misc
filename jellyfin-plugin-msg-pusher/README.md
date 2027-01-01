# SaltedDCat Msg Pusher

Sends new Jellyfin dashboard alerts to ServerChan Max over HTTPS. Alerts include activity log entries without an associated user, such as plugin installation notices.

1. [Install the plugin](../README.md#installation).
2. In **Dashboard → Plugins → SaltedDCat Msg Pusher**, enter your [ServerChan Max SendKey](https://doc.max.ft07.com/api/send/). Leave the domain empty for automatic detection or enter your dedicated domain.
3. Click **Test Push** to send a message using the current settings. Enable **Push new dashboard alerts** and save to start automatic delivery.

Automatic delivery starts disabled and processes new alerts only. The queue holds 128 pending messages in memory and drops new messages when full. Failed sends are logged. The plugin stores the SendKey in plaintext in its configuration and sends alert titles and the server’s local time.
