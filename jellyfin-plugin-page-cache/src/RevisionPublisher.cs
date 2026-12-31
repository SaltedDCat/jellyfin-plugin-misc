using System.Collections.Concurrent;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PageCache;

// A normal LibraryChanged message with empty standard arrays. Only devices
// that requested page versions receive these additional, coalesced notices.
internal sealed class RevisionPublisher(VersionIndex index, ISessionManager sessions, ILogger<RevisionPublisher> logger)
    : BackgroundService
{
    private sealed class Subscription(Revision revision)
    {
        public Revision Last = revision;
        public readonly Dictionary<string, ResourceVersion> Seen = [];
        public DateTime Updated = DateTime.UtcNow;
    }

    private sealed class Notice(Snapshot snapshot) : LibraryUpdateInfo
    {
        public Snapshot PageVersion { get; } = snapshot;
    }

    private readonly ConcurrentDictionary<(Guid User, string Device), Subscription> _clients = new();

    public void Observe(Guid user, string? device, Snapshot snapshot)
    {
        if (string.IsNullOrEmpty(device)) return;
        var client = _clients.GetOrAdd((user, device), _ => new Subscription(snapshot.Revision));
        lock (client)
        {
            client.Updated = DateTime.UtcNow;
            foreach (var pair in snapshot.Items)
            {
                if (client.Seen.Count >= 2048 && !client.Seen.ContainsKey(pair.Key))
                    client.Seen.Remove(client.Seen.Keys.First());
                client.Seen[pair.Key] = pair.Value;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            foreach (var (key, client) in _clients)
            {
                var current = index.Read(key.User);
                Snapshot? change;
                lock (client)
                {
                    if (client.Updated < DateTime.UtcNow.AddDays(-1))
                    {
                        _clients.TryRemove(key, out _);
                        continue;
                    }

                    if (current == client.Last) continue;
                    if (client.Last.Access != current.Access || client.Last.Epoch != current.Epoch) client.Seen.Clear();
                    change = index.Changes(key.User, current, client.Seen);
                    if (change == null) continue;
                }

                try
                {
                    foreach (var session in sessions.Sessions.Where(s => s.UserId == key.User && s.DeviceId == key.Device))
                    {
                        foreach (var controller in session.SessionControllers.Where(c => c.IsSessionActive))
                            await controller.SendMessage(SessionMessageType.LibraryChanged, Guid.NewGuid(),
                                new Notice(change), stoppingToken).ConfigureAwait(false);
                    }

                    lock (client)
                    {
                        client.Last = current;
                        foreach (var pair in change.Items) client.Seen[pair.Key] = pair.Value;
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Unable to send page versions to the active client");
                }
            }
        }
    }
}
