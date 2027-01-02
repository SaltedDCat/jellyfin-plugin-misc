using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Account = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.NoPersonAvatar;

internal sealed record Artwork(string Type, int Index, string Tag, int Width, int Height);
internal sealed record ImageEntry(string Id, string Kind, List<Artwork> Images);
internal sealed record ImagePage(string Scope, long Version, int Total, string? Page, IEnumerable<ImageEntry> Items);
internal sealed record Snapshot(Guid Owner, string Scope, long Version, bool Full, Guid[] Ids, bool Prewarm,
    Dictionary<Guid, BaseItem> Artists, int Offset);

internal sealed class ImageCatalog(ILibraryManager library, IImageProcessor processor, ImageJournal journal,
    IMemoryCache cache)
{
    private static readonly BaseItemKind[] MediaTypes =
    [
        BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.BoxSet,
        BaseItemKind.Audio, BaseItemKind.MusicAlbum, BaseItemKind.MusicArtist, BaseItemKind.MusicVideo,
        BaseItemKind.Book, BaseItemKind.AudioBook
    ];

    private static readonly ImageType[] ArtTypes =
        [ImageType.Primary, ImageType.Thumb, ImageType.Banner, ImageType.Logo, ImageType.Backdrop];

    internal static bool Supports(BaseItemKind kind) =>
        kind == BaseItemKind.CollectionFolder || MediaTypes.Contains(kind);

    private ImageEntry Describe(BaseItem item)
    {
        List<Artwork> images = [];
        foreach (var type in ArtTypes)
        {
            var index = 0;
            foreach (var image in item.GetImages(type))
            {
                var tag = processor.GetImageCacheTag(item, image);
                if (!string.IsNullOrEmpty(tag))
                    images.Add(new(type.ToString(), index, tag, image.Width, image.Height));
                if (type != ImageType.Backdrop) break;
                index++;
            }
        }

        return new(item.Id.ToString("N"), item.GetBaseItemKind().ToString(), images);
    }

    public long Version => journal.Read(null).Version;

    public ImagePage? Read(Account user, long? since, string? scope, string? page, bool prewarm = false)
    {
        var libraries = library.GetUserRootFolder().GetChildren(user, true).OfType<CollectionFolder>()
            .ToDictionary(folder => folder.Id);
        var roots = libraries.Values
            .Where(f => f.CollectionType is null or CollectionType.unknown or CollectionType.movies or
                CollectionType.tvshows or CollectionType.music or CollectionType.musicvideos or
                CollectionType.books or CollectionType.boxsets)
            .SelectMany(f => f.PhysicalFolderIds).Distinct().Order().ToArray();
        var query = new InternalItemsQuery(user)
        {
            TopParentIds = roots,
            IncludeItemTypes = MediaTypes,
            GroupByPresentationUniqueKey = false,
            EnableTotalRecordCount = false,
            Recursive = true
        };
        var log = journal.Read(page == null ? since : null);
        var identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            user.Id, log.Epoch, roots, libraryIds = libraries.Keys.Order().ToArray(),
            user.MaxParentalRatingScore, user.MaxParentalRatingSubScore,
            query.BlockUnratedItems, query.ExcludeInheritedTags, query.IncludeInheritedTags
        });
        var current = Convert.ToHexString(SHA256.HashData(identity));
        Snapshot snapshot;
        if (page != null)
        {
            if (!cache.TryGetValue("utilities:" + page, out Snapshot? saved) || saved == null ||
                saved.Owner != user.Id || saved.Scope != current || saved.Full != (since == null) || saved.Prewarm != prewarm) return null;
            snapshot = saved;
        }
        else
        {
            if (since.HasValue && ((!prewarm && scope != current) || since < log.Floor || since > log.Version)) return null;
            var ids = log.Ids;
            Dictionary<Guid, BaseItem> artists = [];
            if (!since.HasValue)
            {
                ids.UnionWith(libraries.Keys);
                if (roots.Length > 0) ids.UnionWith(library.GetItemIds(query));
            }
            // By-name artists may live outside the physical folder tree. Ask
            // Jellyfin for artists reachable through the user's music only.
            if (roots.Length > 0 && (!since.HasValue || log.Music))
            {
                var music = new InternalItemsQuery(user)
                {
                    TopParentIds = roots,
                    IncludeItemTypes = [BaseItemKind.Audio, BaseItemKind.MusicAlbum, BaseItemKind.MusicVideo],
                    EnableTotalRecordCount = false
                };
                foreach (var artist in library.GetAllArtists(music).Items)
                    artists[artist.Item.Id] = artist.Item;
                if (since.HasValue && !prewarm)
                {
                    var changedArtists = journal.KnownArtists(user.Id);
                    changedArtists.SymmetricExceptWith(artists.Keys);
                    ids.UnionWith(changedArtists);
                }
                else ids.UnionWith(artists.Keys);
            }

            snapshot = new(user.Id, current, log.Version, since == null, ids.ToArray(), prewarm, artists, 0);
        }

        var batch = snapshot.Ids.Skip(snapshot.Offset).Take(200).ToArray();
        Dictionary<Guid, ImageEntry> entries = [];
        if (batch.Length > 0 && roots.Length > 0)
        {
            query.ItemIds = batch;
            foreach (var item in library.GetItemList(query)) entries[item.Id] = Describe(item);
        }

        foreach (var id in batch)
        {
            if (libraries.TryGetValue(id, out var folder)) entries[id] = Describe(folder);
            else if (snapshot.Artists.TryGetValue(id, out var artist)) entries[id] = Describe(artist);
        }

        if (!prewarm)
        {
            var missing = journal.Remember(user.Id, batch, entries);
            if (!snapshot.Full)
                foreach (var id in missing) entries[id] = new(id.ToString("N"), "Removed", []);
        }

        var offset = snapshot.Offset + batch.Length;
        string? next = null;
        if (offset < snapshot.Ids.Length)
        {
            next = Guid.NewGuid().ToString("N");
            cache.Set("utilities:" + next, snapshot with { Offset = offset }, TimeSpan.FromMinutes(15));
        }

        if (page != null) cache.Remove("utilities:" + page);
        return new(current, snapshot.Version, snapshot.Ids.Length, next, entries.Values);
    }
}

[ApiController, Authorize, Route("Utilities/ImageSync")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ImageSyncController(IUserManager users, IServiceProvider services) : ControllerBase
{
    private ImageCatalog Catalog => (ImageCatalog)services.GetService(typeof(ImageCatalog))!;

    private Account? CurrentUser() =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
            ? users.GetUserById(id) : null;

    [HttpGet("Status")]
    public IActionResult StatusInfo()
    {
        if (CurrentUser() == null) return Forbid();
        var enabled = Plugin.Settings.ImageSyncEnabled;
        return Ok(new { Protocol = 1, Enabled = enabled, AcceptsProfiles = enabled, Version = enabled ? Catalog.Version : 0 });
    }

    [HttpPost("Profile")]
    public IActionResult RegisterProfile([FromBody] ArtworkProfile profile)
    {
        if (!Plugin.Settings.ImageSyncEnabled || CurrentUser() is not { } user) return Forbid();
        if (!profile.IsValid) return BadRequest("Invalid artwork profile.");
        ((ImagePrewarmService)services.GetService(typeof(ImagePrewarmService))!).Register(user.Id, profile);
        return NoContent();
    }

    [HttpGet("Manifest")]
    public IActionResult Manifest([FromQuery] string? page = null) => GetPage(null, null, page);

    [HttpGet("Changes")]
    public IActionResult Changes([FromQuery] long since, [FromQuery] string scope, [FromQuery] string? page = null)
        => GetPage(since, scope, page);

    private IActionResult GetPage(long? since, string? scope, string? page)
    {
        if (!Plugin.Settings.ImageSyncEnabled || CurrentUser() is not { } user) return Forbid();
        var result = Catalog.Read(user, since, scope, page);
        return result == null ? Conflict(new { Reason = page == null ? "Reconcile" : "RestartPage" }) : Ok(result);
    }
}
