using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NoPersonAvatar;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("NoPersonAvatar")]
public sealed class NoPersonAvatarController(PersonAvatarCleanupService cleanupService) : ControllerBase
{
    [HttpGet("Stats")]
    public PersonAvatarStats GetStats()
        => cleanupService.GetStats();

    [HttpPost("Cleanup")]
    public Task<CleanupResult> Cleanup(CancellationToken cancellationToken)
        => cleanupService.CleanupAsync(cancellationToken);
}
