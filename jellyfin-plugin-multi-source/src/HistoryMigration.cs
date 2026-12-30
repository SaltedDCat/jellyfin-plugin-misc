using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.MultiSource;

public sealed record MigrationRequest(MissingTarget Source, Guid DestinationId);

internal static class HistoryMigration
{
    internal static bool Merge(IReadOnlyList<UserData> rows, IReadOnlyList<UserData> destinations)
    {
        var ratings = rows.Select(r => r.Rating).OfType<double>().Distinct().ToArray();
        var likes = rows.Select(r => r.Likes).OfType<bool>().Distinct().ToArray();
        if (ratings.Length > 1 || likes.Length > 1 || destinations.Count == 0) return false;

        // Prefer the furthest position for equal timestamps. Stream indexes are file specific.
        var latest = rows.OrderByDescending(r => r.LastPlayedDate).ThenByDescending(r => r.PlaybackPositionTicks).First();
        var playCount = rows.Max(r => r.PlayCount);
        var favorite = rows.Any(r => r.IsFavorite);
        var played = latest.Played;
        foreach (var dest in destinations)
        {
            dest.PlayCount = playCount;
            dest.IsFavorite = favorite;
            dest.PlaybackPositionTicks = latest.PlaybackPositionTicks;
            dest.Played = played;
            dest.LastPlayedDate = latest.LastPlayedDate;
            dest.Rating = ratings.Length == 1 ? ratings[0] : null;
            dest.Likes = likes.Length == 1 ? likes[0] : null;
        }

        return true;
    }

    internal static bool HistoryMatches(UserData expected, UserData actual) =>
        expected.PlayCount == actual.PlayCount && expected.IsFavorite == actual.IsFavorite &&
        expected.PlaybackPositionTicks == actual.PlaybackPositionTicks && expected.Played == actual.Played &&
        expected.LastPlayedDate == actual.LastPlayedDate && expected.Rating == actual.Rating && expected.Likes == actual.Likes;

    internal static bool Transfer(JellyfinDbContext db, Guid from, Guid to, IReadOnlyList<string> keys,
        bool apply, out int transferred)
    {
        transferred = 0;
        if (keys.Count == 0) return false;
        var source = db.UserData.Where(u => u.ItemId == from).ToArray();
        var destination = db.UserData.Where(u => u.ItemId == to).ToList();
        var expected = new List<UserData>();
        foreach (var group in source.GroupBy(u => u.UserId))
        {
            var current = destination.Where(r => r.UserId == group.Key).ToList();
            var rows = current.Concat(group).ToArray();
            foreach (var key in keys.Distinct())
            {
                if (current.Any(r => r.CustomDataKey == key)) continue;
                var added = new UserData { UserId = group.Key, ItemId = to, CustomDataKey = key, User = null, Item = null };
                db.UserData.Add(added);
                current.Add(added);
            }

            if (!Merge(rows, current)) return false;
            expected.AddRange(current);
        }

        transferred = source.Length;
        if (!apply || source.Length == 0) return true;
        db.SaveChanges();
        var saved = db.UserData.AsNoTracking().Where(r => r.ItemId == to).ToArray();
        if (!expected.All(e => saved.Any(s => s.UserId == e.UserId && s.CustomDataKey == e.CustomDataKey &&
            HistoryMatches(e, s)))) return false;
        db.UserData.RemoveRange(source);
        db.SaveChanges();
        return !db.UserData.Any(r => r.ItemId == from);
    }
}
