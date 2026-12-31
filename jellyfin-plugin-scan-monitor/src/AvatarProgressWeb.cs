using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.ScanMonitor;

internal sealed class AvatarProgressWeb : IStartupFilter
{
    private const string Script = "scan-monitor-avatar.js";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    private static Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method)) return next(context);

        var path = request.Path.Value ?? "";
        if (path.EndsWith("/web/" + Script, StringComparison.OrdinalIgnoreCase))
            return ServeScriptAsync(context);

        return path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
            || path.TrimEnd('/').EndsWith("/web", StringComparison.OrdinalIgnoreCase)
            ? AddScriptAsync(context, next) : next(context);
    }

    private static async Task ServeScriptAsync(HttpContext context)
    {
        await using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(
            "Jellyfin.Plugin.ScanMonitor.avatar-progress.js")!;
        context.Response.ContentType = "text/javascript; charset=utf-8";
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static async Task AddScriptAsync(HttpContext context, RequestDelegate next)
    {
        // Request a complete, uncompressed index even when the browser has an older copy.
        var headers = context.Request.Headers;
        var encoding = headers.AcceptEncoding;
        var etag = headers.IfNoneMatch;
        var modified = headers.IfModifiedSince;
        headers.AcceptEncoding = "identity";
        headers.Remove("If-None-Match");
        headers.Remove("If-Modified-Since");

        var response = context.Response;
        var output = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await next(context);
        }
        finally
        {
            response.Body = output;
            headers.AcceptEncoding = encoding;
            headers.IfNoneMatch = etag;
            headers.IfModifiedSince = modified;
        }

        if (response.StatusCode == 200 && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true
            && response.Headers.ContentEncoding.Count == 0 && !response.HasStarted)
        {
            var html = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0)
            {
                var version = typeof(Plugin).Assembly.GetName().Version;
                var bytes = Encoding.UTF8.GetBytes(html.Insert(end, $"<script defer src=\"{Script}?v={version}\"></script>"));
                response.Headers.Remove("ETag");
                response.Headers.CacheControl = "no-cache";
                response.ContentLength = bytes.Length;
                await output.WriteAsync(bytes, context.RequestAborted);
                return;
            }
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(output, context.RequestAborted);
    }
}
