using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoPersonAvatar;

// Coalesce repeated updates to one row per item. A snapshot captures its upper
// bound and IDs under the same lock. Later writes belong to the next sync.
internal sealed class ImageJournal(IApplicationPaths paths, ILibraryManager library, ILogger<ImageJournal> logger)
    : IHostedService, IDisposable
{
    private readonly Lock _gate = new();
    private SqliteConnection? _connection;
    private DateTime _nextPrune;
    private bool _lostEvents;

    private SqliteCommand Command(string sql)
    {
        var cmd = _connection!.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private void Open()
    {
        if (_connection is null)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(paths.DataPath, "utilities-images.db"),
                Pooling = false
            }.ToString());
            db.Open();
            _connection = db;
            using var init = Command("""
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS changes (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT UNIQUE, music INTEGER, time INTEGER);
                CREATE TABLE IF NOT EXISTS state (epoch TEXT, floor INTEGER);
                INSERT INTO state SELECT hex(randomblob(16)),0 WHERE NOT EXISTS (SELECT 1 FROM state);
                CREATE TABLE IF NOT EXISTS seen (
                    user TEXT, id TEXT, artist INTEGER, PRIMARY KEY(user,id)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS prewarm_profiles (
                    user TEXT, profile TEXT, touched INTEGER, version INTEGER, epoch TEXT,
                    PRIMARY KEY(user,profile)) WITHOUT ROWID;
                """);
            init.ExecuteNonQuery();
        }

        if (_lostEvents)
        {
            using var reset = Command("UPDATE state SET epoch=hex(randomblob(16))");
            reset.ExecuteNonQuery();
            _lostEvents = false;
        }

        if (DateTime.UtcNow >= _nextPrune)
        {
            using var trim = Command("""
                UPDATE state SET floor=max(floor,coalesce((SELECT max(seq) FROM changes WHERE time<unixepoch('now','-90 days')),0));
                DELETE FROM changes WHERE time<unixepoch('now','-90 days');
                DELETE FROM prewarm_profiles WHERE touched<unixepoch('now','-90 days');
                """);
            trim.ExecuteNonQuery();
            _nextPrune = DateTime.UtcNow.AddDays(1);
        }
    }

    private void Changed(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not { } item) return;
        var kind = item.GetBaseItemKind();
        if (!ImageCatalog.Supports(kind)) return;
        lock (_gate)
        {
            try
            {
                Open();
                using var cmd = Command("INSERT OR REPLACE INTO changes(id,music,time) VALUES($id,$music,unixepoch())");
                cmd.Parameters.AddWithValue("$id", item.Id.ToString("N"));
                cmd.Parameters.AddWithValue("$music", kind is BaseItemKind.MusicArtist
                    or BaseItemKind.MusicAlbum or BaseItemKind.Audio or BaseItemKind.MusicVideo);
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException e)
            {
                _lostEvents = true;
                logger.LogError(e, "Image change log unavailable. Clients will need to reconcile");
                Dispose();
            }
        }
    }

    public (string Epoch, long Floor, long Version, HashSet<Guid> Ids, bool Music) Read(long? since)
    {
        lock (_gate)
        {
            Open();
            using var cmd = Command("""
                SELECT epoch,floor,max(floor,coalesce((SELECT max(seq) FROM changes),0)) FROM state;
                SELECT id,music FROM changes WHERE seq>$since;
                """);
            cmd.Parameters.AddWithValue("$since", since ?? long.MaxValue);
            using var reader = cmd.ExecuteReader();
            reader.Read();
            var epoch = reader.GetString(0);
            var floor = reader.GetInt64(1);
            var version = reader.GetInt64(2);
            HashSet<Guid> ids = [];
            var music = false;
            reader.NextResult();
            while (reader.Read())
            {
                ids.Add(Guid.Parse(reader.GetString(0)));
                music |= reader.GetBoolean(1);
            }

            return (epoch, floor, version, ids, music);
        }
    }

    public void RegisterProfile(Guid user, ArtworkProfile profile)
    {
        lock (_gate)
        {
            Open();
            using var transaction = _connection!.BeginTransaction();
            using var cmd = Command("""
                INSERT INTO prewarm_profiles(user,profile,touched,version,epoch)
                SELECT $user,$profile,unixepoch(),floor,epoch FROM state
                WHERE true ON CONFLICT(user,profile) DO UPDATE SET touched=unixepoch();
                DELETE FROM prewarm_profiles WHERE user=$user AND profile NOT IN (
                    SELECT profile FROM prewarm_profiles WHERE user=$user
                    ORDER BY (profile=$profile) DESC,touched DESC LIMIT 3);
                """);
            cmd.Transaction = transaction;
            cmd.Parameters.AddWithValue("$user", user.ToString("N"));
            cmd.Parameters.AddWithValue("$profile", JsonSerializer.Serialize(profile));
            cmd.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public List<RegisteredArtworkProfile> GetProfiles()
    {
        lock (_gate)
        {
            Open();
            using var cmd = Command("""
                SELECT user,profile,version,epoch FROM prewarm_profiles
                WHERE touched>=unixepoch('now','-90 days') ORDER BY touched DESC
                """);
            using var reader = cmd.ExecuteReader();
            List<RegisteredArtworkProfile> profiles = [];
            while (reader.Read())
            {
                var json = reader.GetString(1);
                if (JsonSerializer.Deserialize<ArtworkProfile>(json) is { } profile)
                    profiles.Add(new(Guid.Parse(reader.GetString(0)), json, profile, reader.GetInt64(2), reader.GetString(3)));
            }

            return profiles;
        }
    }

    public void AdvanceProfile(RegisteredArtworkProfile profile, long version, string epoch)
    {
        lock (_gate)
        {
            Open();
            using var cmd = Command("""
                UPDATE prewarm_profiles SET version=$version,epoch=$epoch
                WHERE user=$user AND profile=$profile AND version=$previous AND epoch=$previousEpoch
                """);
            cmd.Parameters.AddWithValue("$user", profile.User.ToString("N"));
            cmd.Parameters.AddWithValue("$profile", profile.Key);
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$epoch", epoch);
            cmd.Parameters.AddWithValue("$previous", profile.Version);
            cmd.Parameters.AddWithValue("$previousEpoch", profile.Epoch);
            cmd.ExecuteNonQuery();
        }
    }

    public HashSet<Guid> KnownArtists(Guid user)
    {
        lock (_gate)
        {
            Open();
            using var cmd = Command("SELECT id FROM seen WHERE user=$u AND artist=1");
            cmd.Parameters.AddWithValue("$u", user.ToString("N"));
            using var reader = cmd.ExecuteReader();
            HashSet<Guid> ids = [];
            while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
            return ids;
        }
    }

    // Never send a removed ID to an account that has not previously seen it.
    public HashSet<Guid> Remember(Guid user, Guid[] ids, Dictionary<Guid, ImageEntry> entries)
    {
        lock (_gate)
        {
            Open();
            using var tx = _connection!.BeginTransaction();
            using var cmd = Command("INSERT OR IGNORE INTO seen VALUES($u,$id,$artist)");
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$u", user.ToString("N"));
            var id = cmd.Parameters.Add("$id", SqliteType.Text);
            var artist = cmd.Parameters.Add("$artist", SqliteType.Integer);
            foreach (var entry in entries.Values)
            {
                id.Value = entry.Id;
                artist.Value = entry.Kind == nameof(BaseItemKind.MusicArtist);
                cmd.ExecuteNonQuery();
            }

            HashSet<Guid> removed = [];
            cmd.CommandText = "SELECT 1 FROM seen WHERE user=$u AND id=$id";
            foreach (var missing in ids.Where(i => !entries.ContainsKey(i)))
            {
                id.Value = missing.ToString("N");
                if (cmd.ExecuteScalar() != null) removed.Add(missing);
            }

            tx.Commit();
            return removed;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded += Changed;
        library.ItemUpdated += Changed;
        library.ItemRemoved += Changed;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= Changed;
        library.ItemUpdated -= Changed;
        library.ItemRemoved -= Changed;
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}
