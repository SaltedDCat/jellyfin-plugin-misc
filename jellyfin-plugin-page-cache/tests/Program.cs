using Jellyfin.Plugin.PageCache;
using MediaBrowser.Model.Dto;

var index = new VersionIndex();
var user = Guid.NewGuid();
var other = Guid.NewGuid();
var episode = Guid.NewGuid();
var season = Guid.NewGuid();
var series = Guid.NewGuid();
BaseItemDto[] cards = [new() { Id = episode, SeasonId = season, SeriesId = series }];
var first = index.Read(user);
index.Change(Guid.Empty, episode, [season, series]);
if (index.Capture(user, first, cards) != null) throw new Exception("Stale response");
var media = index.Capture(user, index.Read(user), cards)!;
ResourceVersion Get(Snapshot s, Guid id) => s.Items[id.ToString("N")];
if (Get(media, series).Children == 0 || Get(media, season).Children == 0 ||
    Get(media, episode).Details == 0 || Get(media, series).Details != 0) throw new Exception("Hierarchy");
var previous = index.Read(other);
index.Change(user, episode, [season, series]);
if (index.Read(other) != previous || index.Read(user).User == 0 ||
    Get(index.Capture(other, previous, cards)!, episode) != Get(media, episode)) throw new Exception("User isolation");
index.AccessChanged(user);
if (index.Read(user).Access == 0 || index.Read(other) != previous) throw new Exception("Access");
if (new VersionIndex().Read(user).Epoch == first.Epoch) throw new Exception("Restart");
Console.WriteLine("Page cache version tests passed.");
var known = index.Capture(user, index.Read(user), cards)!;
index.Change(Guid.Empty, Guid.NewGuid(), [season, series]);
var delta = index.Changes(user, index.Read(user), known.Items)!;
if (delta.Items.Count != 2 || delta.Items.ContainsKey(episode.ToString("N"))) throw new Exception("Device delta");
Console.WriteLine("Page cache delta tests passed.");
