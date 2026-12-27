using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ModernSearch;

[ApiController, Authorize, Route("ModernSearch")]
public sealed class ModernSearchController(SearchIndex index, ISearchManager manager,
    ILibraryManager library, IUserManager users) : ControllerBase
{
    [HttpGet("Status"), Authorize(Policy = Policies.RequiresElevation)]
    public IActionResult Status() => Ok(index.Status);

    [HttpPost("Rebuild"), Authorize(Policy = Policies.RequiresElevation)]
    public IActionResult Rebuild()
    {
        index.Rebuild();
        return Accepted();
    }

    private bool TryGetUserId(out Guid userId) =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out userId)
        && (userId != Guid.Empty || User.IsInRole("Administrator"));

    [HttpGet("Lyrics/{itemId:guid}")]
    public IActionResult Lyrics(Guid itemId)
    {
        if (!TryGetUserId(out var userId)) return Forbid();
        var user = userId == Guid.Empty ? null : users.GetUserById(userId);
        if (userId != Guid.Empty && user is null) return Forbid();
        if (itemId == Guid.Empty || library.GetItemById<Audio>(itemId, user) is not { } audio)
            return NotFound();

        var paths = audio.GetMediaStreams().Where(s => s.Type == MediaStreamType.Lyric)
            .Select(s => s.Path)
            .Concat(audio.LyricFiles)
            .Append(Path.ChangeExtension(audio.Path, ".lrc"));
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)
                || !string.Equals(Path.GetExtension(path), ".lrc", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                return File(System.IO.File.OpenRead(path), "text/plain", Path.GetFileName(path));
            }
            catch (IOException) { } // A library scan may still reference a removed file.
            catch (UnauthorizedAccessException) { }
        }

        return NotFound();
    }

    [HttpGet("Search")]
    public async Task<IActionResult> Search([FromQuery] string q, [FromQuery] Guid? parentId,
        [FromQuery] BaseItemKind? type, [FromQuery] int limit = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length > 128 || limit is < 1 or > 100) return BadRequest();
        if (!TryGetUserId(out var userId)) return Forbid();
        var results = await manager.GetSearchHintsAsync(new SearchQuery
        {
            UserId = userId, ParentId = parentId, SearchTerm = q, Limit = limit,
            IncludeItemTypes = type.HasValue ? [type.Value] : []
        }, ct);
        return Ok(new
        {
            results.TotalRecordCount,
            Items = results.Items.Select(h => new
            {
                h.Item.Id, h.Item.Name, h.Item.OriginalTitle, h.Item.ProductionYear,
                Type = h.Item.GetBaseItemKind().ToString()
            })
        });
    }
}
