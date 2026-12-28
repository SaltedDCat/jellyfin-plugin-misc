using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.WebDavProxy;

internal sealed class WebDavProxyStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<WebDavProxyMiddleware>();
            next(app);
        };
    }
}

internal sealed class WebDavProxyMiddleware(RequestDelegate next, WebDavProxyService proxy)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (!WebDavProxyService.MatchesPrefix(context.Request.Path))
        {
            return next(context);
        }

        return proxy.HandleAsync(context, Plugin.Settings);
    }
}
