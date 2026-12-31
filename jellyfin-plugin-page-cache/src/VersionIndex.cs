using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.PageCache;

internal readonly record struct Revision(string Epoch, long Library, long User, long Access);
internal readonly record struct ResourceVersion(long Details, long Children);
internal sealed record Snapshot(int Protocol, Revision Revision, Dictionary<string, ResourceVersion> Items);

internal sealed class VersionIndex
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid User, Guid Item), ResourceVersion> _versions = [];
    private readonly Dictionary<Guid, long> _users = [];
    private readonly Dictionary<Guid, long> _access = [];
    private string _epoch = Guid.NewGuid().ToString("N");
    private long _sequence;
    private long _library;

    public Revision Read(Guid user)
    {
        lock (_gate)
        {
            return new(_epoch, _library, _users.GetValueOrDefault(user), _access.GetValueOrDefault(user));
        }
    }

    public void AccessChanged(Guid user)
    {
        lock (_gate) _access[user] = ++_sequence;
    }

    public void Change(Guid user, Guid id, IEnumerable<Guid> ancestors)
    {
        lock (_gate)
        {
            // Never silently evict a counter and reuse its initial value.
            if (_versions.Count >= 250000 || id == Guid.Empty)
            {
                _epoch = Guid.NewGuid().ToString("N");
                _versions.Clear();
            }

            long next = ++_sequence;
            if (user == Guid.Empty) _library = next;
            else _users[user] = next;
            _versions[(user, id)] = new(next, next);
            foreach (var parent in ancestors)
            {
                if (parent == Guid.Empty || parent == id) continue;
                var key = (user, parent);
                _versions[key] = _versions.GetValueOrDefault(key) with { Children = next };
            }
        }
    }

    private ResourceVersion Get(Guid user, Guid id)
    {
        var media = _versions.GetValueOrDefault((Guid.Empty, id));
        var personal = _versions.GetValueOrDefault((user, id));
        return new(Math.Max(media.Details, personal.Details), Math.Max(media.Children, personal.Children));
    }

    public Snapshot? Changes(Guid user, Revision current, Dictionary<string, ResourceVersion> known)
    {
        lock (_gate)
        {
            if (Read(user) != current) return null;
            Dictionary<string, ResourceVersion> delta = [];
            foreach (var pair in known)
            {
                var version = Get(user, Guid.Parse(pair.Key));
                if (version != pair.Value) delta[pair.Key] = version;
            }
            return new(1, current, delta);
        }
    }

    public Snapshot? Capture(Guid user, Revision started, IEnumerable<BaseItemDto> items)
    {
        lock (_gate)
        {
            if (Read(user) != started) return null;
            Dictionary<string, ResourceVersion> versions = [];
            void Add(Guid id)
            {
                if (id == Guid.Empty) return;
                versions[id.ToString("N")] = Get(user, id);
            }
            foreach (var item in items)
            {
                Add(item.Id);
                Add(item.SeriesId.GetValueOrDefault());
                Add(item.SeasonId.GetValueOrDefault());
            }

            return new(1, started, versions);
        }
    }
}

internal sealed class ChangeListener(ILibraryManager library, IUserDataManager data, IUserManager users, VersionIndex index)
    : IHostedService
{
    private void Media(object? sender, ItemChangeEventArgs e) => Track(Guid.Empty, e.Item, e.Parent);
    private void Personal(object? sender, UserDataSaveEventArgs e) => Track(e.UserId, e.Item, null);
    private void Access(object? sender, Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User> e)
        => index.AccessChanged(e.Argument.Id);

    private void Track(Guid user, BaseItem? item, BaseItem? parent)
    {
        // Use already loaded IDs, including the old parent on removal. Other
        // hierarchies (virtual views, playlists, etc.) use the library revision.
        Guid season = item is Episode episode ? episode.SeasonId : Guid.Empty;
        Guid series = item switch { Episode ep => ep.SeriesId, Season s => s.SeriesId, _ => Guid.Empty };
        index.Change(user, item?.Id ?? Guid.Empty,
            [item?.ParentId ?? Guid.Empty, item?.OwnerId ?? Guid.Empty, parent?.Id ?? Guid.Empty, season, series]);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded += Media;
        library.ItemUpdated += Media;
        library.ItemRemoved += Media;
        data.UserDataSaved += Personal;
        users.OnUserUpdated += Access;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= Media;
        library.ItemUpdated -= Media;
        library.ItemRemoved -= Media;
        data.UserDataSaved -= Personal;
        users.OnUserUpdated -= Access;
        return Task.CompletedTask;
    }
}
