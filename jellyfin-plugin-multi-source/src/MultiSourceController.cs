using System.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.MultiSource;

[ApiController]
[Route("MultiSource")]
public sealed class MultiSourceController(
    NstrmIndexService index,
    ILibraryManager library,
    IUserManager users) : ControllerBase
{
    [HttpGet("Items/{itemId}")]
    [Authorize]
    public ActionResult<ItemSourcesResponse> GetItemSources([FromRoute] Guid itemId)
    {
        var config = Plugin.Settings;
        if (!config.Enabled)
        {
            return NotFound();
        }

        var item = library.GetItemById(itemId);
        if (item is not Video)
        {
            return NotFound();
        }

        var userIdClaim = User.FindFirst("Jellyfin-UserId")?.Value
            ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (Guid.TryParse(userIdClaim, out var userId) && userId != Guid.Empty)
        {
            var user = users.GetUserById(userId);
            if (user is not null && !item.IsVisible(user))
            {
                return NotFound();
            }
        }

        IPAddress? clientIp = null;
        if (Request.Headers.TryGetValue("X-Forwarded-For", out var xff))
        {
            var first = xff.FirstOrDefault()?.Split(',')[0].Trim();
            if (IPAddress.TryParse(first, out var parsed))
            {
                clientIp = parsed;
            }
        }

        clientIp ??= HttpContext.Connection.RemoteIpAddress;
        var response = index.GetItemSources(item, clientIp, config);
        return Ok(response);
    }

    [HttpGet("Admin/Status")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<AdminStatusDto> GetStatus()
        => Ok(index.GetStatus());

    [HttpGet("Admin/Diagnostics")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<IReadOnlyList<IndexIssue>> GetDiagnostics() => Ok(index.GetIssues());

    [HttpPost("Admin/Scan")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<ScanSummaryDto>> ScanNow(CancellationToken cancellationToken)
    {
        var summary = await index.ScanAllAsync(progress: null, cancellationToken).ConfigureAwait(false);
        return Ok(summary);
    }
}
