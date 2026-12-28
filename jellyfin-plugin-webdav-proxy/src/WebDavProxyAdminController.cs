using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WebDavProxy;

[ApiController, Authorize(Policy = Policies.RequiresElevation), Route("WebDavProxyAdmin")]
public sealed class WebDavProxyAdminController(WebDavProxyService proxy) : ControllerBase
{
    public sealed record TestRequest(
        string UpstreamUrl,
        bool ManagedCredentials = false,
        string? UpstreamUsername = null,
        string? UpstreamPassword = null,
        int TimeoutSeconds = 15);

    [HttpPost("Test")]
    public Task<WebDavProxyService.TestResult> Test([FromBody] TestRequest input, CancellationToken cancellationToken)
    {
        return proxy.TestUpstreamAsync(
            input.UpstreamUrl,
            input.ManagedCredentials,
            input.UpstreamUsername,
            input.UpstreamPassword,
            input.TimeoutSeconds,
            cancellationToken);
    }
}
