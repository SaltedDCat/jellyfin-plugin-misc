using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MultiSource;

internal sealed class MultiSourceStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<MultiSourceMiddleware>();
            next(app);
        };
    }
}

internal sealed partial class MultiSourceMiddleware(
    RequestDelegate next,
    NstrmIndexService index,
    ILogger<MultiSourceMiddleware> logger)
{
    private const string ScriptFileName = "multi-source-web.js";
    private const string QuerySourceId = "_msId";
    private const string QuerySourceKey = "_msKey";
    private const string HeaderSourceId = "X-MultiSource-Id";
    private const string HeaderSourceKey = "X-MultiSource-Key";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lazy<byte[]> EmbeddedScriptBytes = new(LoadEmbeddedScript);
    private static readonly string ScriptVersion = typeof(MultiSourceMiddleware).Assembly.GetName().Version?.ToString() ?? "0.1.0.0";
    private static readonly string ScriptETag = $"\"ms-js-{ScriptVersion}\"";
    private static readonly string IndexETagSuffix = $"-ms{ScriptVersion}";

    [GeneratedRegex(@"^(.*/)?web(?:/|/(?:index\.html))?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebIndexPathRegex();

    [GeneratedRegex(@"^(.*/)?(?:Users/[^/]+/)?Items/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})$", RegexOptions.IgnoreCase)]
    private static partial Regex ItemGetPathRegex();

    [GeneratedRegex(@"^(.*/)?Items/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoPathRegex();

    public Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var method = context.Request.Method;

        if (HttpMethods.IsGet(method) && IsScriptPath(path))
        {
            return ServeScriptAsync(context);
        }

        var config = Plugin.Settings;
        if (!config.Enabled)
        {
            return next(context);
        }

        if (config.EnableWebUi && HttpMethods.IsGet(method) && WebIndexPathRegex().IsMatch(path))
        {
            return InjectWebScriptAsync(context);
        }

        if (HttpMethods.IsGet(method) && TryRewriteVirtualItemGet(context, path, index))
        {
            return next(context);
        }

        if ((HttpMethods.IsPost(method) || HttpMethods.IsGet(method)) && PlaybackInfoPathRegex().IsMatch(path))
        {
            return HandlePlaybackInfoAsync(context, path, config);
        }

        return next(context);
    }

    internal static bool IsScriptPath(string path)
        => path.EndsWith("/" + ScriptFileName, StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/MultiSource/web.js", StringComparison.OrdinalIgnoreCase);

    internal static bool TryRewriteVirtualItemGet(HttpContext context, string path, NstrmIndexService indexService)
    {
        var match = ItemGetPathRegex().Match(path);
        if (!match.Success)
        {
            return false;
        }

        var idSegment = match.Groups[2].Value;
        if (!indexService.TryGetMirrorBySourceId(idSegment, out var mirror))
        {
            return false;
        }

        var group = match.Groups[2];
        var rewritten = string.Concat(path.AsSpan(0, group.Index), mirror.OwnerVersionId.ToString("N"), path.AsSpan(group.Index + group.Length));
        context.Request.Path = rewritten;
        return true;
    }

    private static Task ServeScriptAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "public, max-age=3600";
        context.Response.Headers.ETag = ScriptETag;

        if (context.Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), ScriptETag, StringComparison.Ordinal)))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }

        var bytes = EmbeddedScriptBytes.Value;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/javascript; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
    }

    private async Task InjectWebScriptAsync(HttpContext context)
    {
        var originalAcceptEncoding = context.Request.Headers.AcceptEncoding;
        var originalIfNoneMatch = context.Request.Headers.IfNoneMatch;

        // Ensure downstream static file middleware returns plain HTML so we can inject safely.
        context.Request.Headers.AcceptEncoding = "identity";

        if (!string.IsNullOrEmpty(originalIfNoneMatch))
        {
            var stripped = originalIfNoneMatch.ToString().Replace(IndexETagSuffix, "", StringComparison.Ordinal);
            context.Request.Headers.IfNoneMatch = stripped;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Request.Headers.AcceptEncoding = originalAcceptEncoding;
            context.Request.Headers.IfNoneMatch = originalIfNoneMatch;
            context.Response.Body = originalBody;
        }

        var contentType = context.Response.ContentType ?? "";
        var shouldInject = context.Response.StatusCode == StatusCodes.Status200OK
            && contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase);

        if (context.Response.Headers.ETag.Count > 0)
        {
            var rawEtag = context.Response.Headers.ETag.ToString();
            if (!rawEtag.Contains(IndexETagSuffix, StringComparison.Ordinal))
            {
                var updatedEtag = rawEtag.EndsWith('"')
                    ? rawEtag[..^1] + IndexETagSuffix + "\""
                    : rawEtag + IndexETagSuffix;
                context.Response.Headers.ETag = updatedEtag;
            }
        }

        if (!shouldInject)
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        buffer.Position = 0;
        var html = Utf8NoBom.GetString(buffer.ToArray());
        var injected = InjectScriptTag(html, ScriptVersion);
        var outputBytes = Utf8NoBom.GetBytes(injected);

        context.Response.ContentLength = outputBytes.Length;
        await originalBody.WriteAsync(outputBytes, context.RequestAborted).ConfigureAwait(false);
    }

    internal static string InjectScriptTag(string html, string version)
    {
        if (html.Contains(ScriptFileName, StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var tag = $"<script defer src=\"{ScriptFileName}?v={Uri.EscapeDataString(version)}\"></script>";
        var headClose = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return headClose >= 0 ? html.Insert(headClose, tag) : html + tag;
    }

    private async Task HandlePlaybackInfoAsync(HttpContext context, string path, Configuration config)
    {
        var match = PlaybackInfoPathRegex().Match(path);
        if (!match.Success || !Guid.TryParse(match.Groups[2].Value, out var routeItemId))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var queryDict = QueryHelpers.ParseQuery(context.Request.QueryString.Value ?? "");
        string? explicitSourceId = GetFirstValue(queryDict, QuerySourceId) ?? GetHeaderValue(context, HeaderSourceId);
        string? explicitSourceKey = GetFirstValue(queryDict, QuerySourceKey) ?? GetHeaderValue(context, HeaderSourceKey);

        var hasCustomQuery = queryDict.Remove(QuerySourceId) | queryDict.Remove(QuerySourceKey);
        if (hasCustomQuery)
        {
            context.Request.QueryString = RebuildQueryString(queryDict);
        }

        string? bodyText = null;
        JsonObject? bodyJson = null;
        string? mediaSourceIdPropName = null;
        string? incomingMediaSourceId = GetFirstValue(queryDict, "MediaSourceId");

        var isPostJson = HttpMethods.IsPost(context.Request.Method)
            && (context.Request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) ?? false);

        if (isPostJson)
        {
            context.Request.EnableBuffering();
            using (var reader = new StreamReader(context.Request.Body, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
            {
                bodyText = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            }

            context.Request.Body.Position = 0;

            if (!string.IsNullOrWhiteSpace(bodyText))
            {
                try
                {
                    bodyJson = JsonNode.Parse(bodyText) as JsonObject;
                    if (bodyJson is not null)
                    {
                        foreach (var kv in bodyJson)
                        {
                            if (kv.Key.Equals("MediaSourceId", StringComparison.OrdinalIgnoreCase))
                            {
                                mediaSourceIdPropName = kv.Key;
                                if (string.IsNullOrEmpty(incomingMediaSourceId) && kv.Value is JsonValue jv && jv.TryGetValue<string>(out var msVal))
                                {
                                    incomingMediaSourceId = msVal;
                                }

                                break;
                            }
                        }
                    }
                }
                catch (JsonException ex)
                {
                    logger.LogDebug(ex, "MultiSource 无法解析 PlaybackInfo JSON body");
                }
            }
        }

        // If caller already targets a virtual mirror ID (e.g., audio/subtitle renegotiation), keep it untouched.
        if (!string.IsNullOrEmpty(incomingMediaSourceId) && index.TryGetMirrorBySourceId(incomingMediaSourceId, out _))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var versionId = routeItemId;
        if (!string.IsNullOrEmpty(incomingMediaSourceId) && Guid.TryParse(incomingMediaSourceId, out var parsedMsId))
        {
            versionId = parsedMsId;
        }

        var clientIp = ResolveClientIp(context);
        var targetMirror = index.ResolvePlaybackTarget(versionId, explicitSourceId, explicitSourceKey, clientIp, config);

        if (targetMirror is not null)
        {
            if (HasQueryKey(queryDict, "MediaSourceId") || HttpMethods.IsGet(context.Request.Method))
            {
                SetQueryValue(queryDict, "MediaSourceId", targetMirror.SourceId);
                context.Request.QueryString = RebuildQueryString(queryDict);
            }

            if (bodyJson is not null)
            {
                var prop = mediaSourceIdPropName ?? "MediaSourceId";
                bodyJson[prop] = targetMirror.SourceId;
                var newBodyBytes = Utf8NoBom.GetBytes(bodyJson.ToJsonString());
                context.Request.Body = new MemoryStream(newBodyBytes, writable: false);
                context.Request.ContentLength = newBodyBytes.Length;
            }
        }

        await next(context).ConfigureAwait(false);
    }

    private static string? GetFirstValue(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query, string key)
    {
        foreach (var kv in query)
        {
            if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                var val = kv.Value.FirstOrDefault();
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
        }

        return null;
    }

    private static bool HasQueryKey(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query, string key)
        => query.Keys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static void SetQueryValue(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query, string key, string value)
    {
        var existingKey = query.Keys.FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
        query[existingKey] = value;
    }

    private static string? GetHeaderValue(HttpContext context, string name)
    {
        if (context.Request.Headers.TryGetValue(name, out var values))
        {
            var val = values.FirstOrDefault();
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }

        return null;
    }

    private static QueryString RebuildQueryString(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var kv in query)
        {
            foreach (var v in kv.Value)
            {
                pairs.Add(new KeyValuePair<string, string?>(kv.Key, v));
            }
        }

        return QueryString.Create(pairs);
    }

    private static IPAddress? ResolveClientIp(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xff))
        {
            var first = xff.FirstOrDefault()?.Split(',')[0].Trim();
            if (IPAddress.TryParse(first, out var forwardedIp))
            {
                return forwardedIp;
            }
        }

        return context.Connection.RemoteIpAddress;
    }

    private static byte[] LoadEmbeddedScript()
    {
        var assembly = typeof(MultiSourceMiddleware).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(ScriptFileName, StringComparison.OrdinalIgnoreCase));
        if (resourceName is null)
        {
            return [];
        }

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return [];
        }

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
