using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.MultiSource;

internal sealed record DirectoryIndex(
    DateTime ModifiedUtc,
    DateTime ScannedUtc,
    IReadOnlyList<VideoFileDescriptor> Videos,
    IReadOnlyList<MirrorSourceEntry> Mirrors,
    int MissingVideos = 0,
    int UnindexedMirrors = 0,
    IReadOnlyList<IndexIssue>? Issues = null);

// A directory is the unit of matching: adding a longer video stem can change another video's mirrors.
internal sealed class NstrmIndexStore(string dataPath)
{
    private readonly string _folder = Path.Combine(dataPath, "multi-source");

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(_folder);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_folder, "index.db"),
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    public (Dictionary<string, DirectoryIndex> Directories, DateTime? LastScan) Load()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS directories (
                path TEXT PRIMARY KEY, modified INTEGER NOT NULL, scanned INTEGER NOT NULL,
                videos TEXT NOT NULL, mirrors TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS issues (path TEXT PRIMARY KEY, details TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS diagnostics (path TEXT PRIMARY KEY, missing INTEGER NOT NULL, unindexed INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS full_scan (id INTEGER PRIMARY KEY CHECK(id=1), completed INTEGER NOT NULL);
            SELECT completed FROM full_scan WHERE id=1;
            """;
        DateTime? lastScan = cmd.ExecuteScalar() is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        var rows = new Dictionary<string, DirectoryIndex>(StringComparer.Ordinal);
        cmd.CommandText = "SELECT path, modified, scanned, videos, mirrors, IFNULL(missing,0), IFNULL(unindexed,0), details FROM directories LEFT JOIN diagnostics USING(path) LEFT JOIN issues USING(path)";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(reader.GetString(0), new DirectoryIndex(
                new DateTime(reader.GetInt64(1), DateTimeKind.Utc),
                new DateTime(reader.GetInt64(2), DateTimeKind.Utc),
                JsonSerializer.Deserialize<List<VideoFileDescriptor>>(reader.GetString(3))!,
                JsonSerializer.Deserialize<List<MirrorSourceEntry>>(reader.GetString(4))!,
                reader.GetInt32(5), reader.GetInt32(6),
                reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<List<IndexIssue>>(reader.GetString(7))));
        }

        return (rows, lastScan);
    }

    public void Save(Dictionary<string, DirectoryIndex?> changes, DateTime? fullScan, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (fullScan.HasValue)
        {
            cmd.CommandText = "DELETE FROM issues; DELETE FROM diagnostics; DELETE FROM directories; INSERT OR REPLACE INTO full_scan VALUES (1, $time)";
            cmd.Parameters.AddWithValue("$time", fullScan.Value.Ticks);
            cmd.ExecuteNonQuery();
        }

        foreach (var (path, row) in changes)
        {
            token.ThrowIfCancellationRequested();
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$path", path);
            if (row is null)
            {
                cmd.CommandText = "DELETE FROM issues WHERE path=$path; DELETE FROM diagnostics WHERE path=$path; DELETE FROM directories WHERE path=$path";
            }
            else
            {
                cmd.CommandText = "INSERT OR REPLACE INTO directories VALUES ($path, $modified, $scanned, $videos, $mirrors); " +
                    "INSERT OR REPLACE INTO diagnostics VALUES ($path, $missing, $unindexed); " +
                    "INSERT OR REPLACE INTO issues VALUES ($path, $details)";
                cmd.Parameters.AddWithValue("$details", JsonSerializer.Serialize(row.Issues ?? []));
                cmd.Parameters.AddWithValue("$missing", row.MissingVideos);
                cmd.Parameters.AddWithValue("$unindexed", row.UnindexedMirrors);
                cmd.Parameters.AddWithValue("$modified", row.ModifiedUtc.Ticks);
                cmd.Parameters.AddWithValue("$scanned", row.ScannedUtc.Ticks);
                cmd.Parameters.AddWithValue("$videos", JsonSerializer.Serialize(row.Videos));
                cmd.Parameters.AddWithValue("$mirrors", JsonSerializer.Serialize(row.Mirrors));
            }

            cmd.ExecuteNonQuery();
        }

        token.ThrowIfCancellationRequested();
        tx.Commit();
    }
}
