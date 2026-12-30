using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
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

internal sealed record ResolvedWebScript(
    byte[] Bytes,
    string VersionTag,
    string ETag,
    string SourceKind,
    bool NoCache);

internal sealed partial class MultiSourceMiddleware(
    RequestDelegate next,
    NstrmIndexService index,
    IApplicationPaths appPaths,
    ILogger<MultiSourceMiddleware> logger)
{
    private const string ScriptFileName = "multi-source-web.js";
    private const string WebAssetRelativePath = "assets/plugins/multi-source-web.js";
    private const string QuerySourceId = "_msId";
    private const string QuerySourceKey = "_msKey";
    private const string HeaderSourceId = "X-MultiSource-Id";
    private const string HeaderSourceKey = "X-MultiSource-Key";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lazy<byte[]> EmbeddedScriptBytes = new(LoadEmbeddedScript);
    private static readonly string ScriptVersion = typeof(MultiSourceMiddleware).Assembly.GetName().Version?.ToString() ?? "0.1.0.0";

    [GeneratedRegex(@"^(.*/)?web(?:/|/(?:index\.html))?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebIndexPathRegex();

    [GeneratedRegex(@"(?:@multi-source-web-version:\s*|__saltedDCatMultiSourceWebVersion\s*=\s*[""'])([0-9]+(?:\.[0-9]+){1,3})", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptVersionHeaderRegex();

    [GeneratedRegex(@"^(.*/)?(?:Users/[^/]+/)?Items/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})$", RegexOptions.IgnoreCase)]
    private static partial Regex ItemGetPathRegex();

    [GeneratedRegex(@"^(.*/)?Items/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})/Images(?:/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ItemImagesPathRegex();

    [GeneratedRegex(@"^(.*/)?Videos/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})/Trickplay/(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrickplayPathRegex();

    [GeneratedRegex(@"^(.*/)?MediaSegments/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})$", RegexOptions.IgnoreCase)]
    private static partial Regex MediaSegmentsPathRegex();

    [GeneratedRegex(@"^(.*/)?Episode/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})/(?:Segments(?:/[^/]+)?|IntroSkipperSegments|IntroTimestamps)$", RegexOptions.IgnoreCase)]
    private static partial Regex IntroSkipperPathRegex();

    [GeneratedRegex(@"^(.*/)?Items/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoPathRegex();

    public Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var method = context.Request.Method;
        var config = Plugin.Settings;

        if (HttpMethods.IsGet(method) && IsScriptPath(path))
        {
            return ServeScriptAsync(context, config);
        }

        if (!config.Enabled)
        {
            return next(context);
        }

        if (config.EnableWebUi && HttpMethods.IsGet(method) && WebIndexPathRegex().IsMatch(path))
        {
            return InjectWebScriptAsync(context, config);
        }

        if (HttpMethods.IsGet(method) && TryRewriteVirtualItemGet(context, path, index))
        {
            return next(context);
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && TryRewriteVirtualItemImages(context, path, index))
        {
            return next(context);
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && TryRewriteTrickplay(context, path, index))
        {
            return next(context);
        }

        if (HttpMethods.IsGet(method) && TryRewriteMediaSegments(context, path, index))
        {
            return next(context);
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method))
            && TryRewriteIntroSkipper(context, path, index))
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
    {
        if (path.Contains("/assets/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return path.EndsWith("/" + ScriptFileName, StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/MultiSource/web.js", StringComparison.OrdinalIgnoreCase);
    }

    internal static Version? ParseScriptVersion(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = ScriptVersionHeaderRegex().Match(text);
        if (match.Success && Version.TryParse(match.Groups[1].Value, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    internal static int CompareVersions(Version? a, Version? b)
    {
        if (a is null && b is null)
        {
            return 0;
        }

        if (a is null)
        {
            return -1;
        }

        if (b is null)
        {
            return 1;
        }

        var cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
        if (cmp != 0)
        {
            return cmp;
        }

        return Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
    }

    internal static bool IsExternalScriptUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith('/');
    }

    private static Version? GetScriptHeaderVersion(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        var len = Math.Min(bytes.Length, 512);
        var header = Encoding.UTF8.GetString(bytes, 0, len);
        return ParseScriptVersion(header);
    }

    internal static ResolvedWebScript ResolveWebScript(
        string? webPath,
        Configuration config,
        byte[] embeddedBytes,
        string embeddedVersionFallback,
        ILogger? logger = null)
    {
        var embeddedVersion = GetScriptHeaderVersion(embeddedBytes);
        if (embeddedVersion is null && Version.TryParse(embeddedVersionFallback, out var parsedFallback))
        {
            embeddedVersion = parsedFallback;
        }

        var overridePath = config.WebAssetOverridePath?.Trim();
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string? overrideCandidate = null;
            if (Path.IsPathRooted(overridePath) && File.Exists(overridePath))
            {
                overrideCandidate = overridePath;
            }
            else if (!IsExternalScriptUrl(overridePath))
            {
                var combined = !string.IsNullOrWhiteSpace(webPath)
                    ? Path.Combine(webPath, overridePath)
                    : overridePath;
                if (File.Exists(combined))
                {
                    overrideCandidate = combined;
                }
            }

            if (overrideCandidate is not null)
            {
                try
                {
                    var bytes = File.ReadAllBytes(overrideCandidate);
                    var ver = GetScriptHeaderVersion(bytes)?.ToString() ?? "override";
                    var ticks = File.GetLastWriteTimeUtc(overrideCandidate).Ticks;
                    return new ResolvedWebScript(
                        bytes,
                        $"{ver}-override-{ticks}",
                        $"\"ms-js-override-{ticks}\"",
                        "override",
                        NoCache: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger?.LogDebug(ex, "MultiSource 无法读取 Override 脚本: {Path}", overrideCandidate);
                }
            }
        }

        if (config.WebAssetMode != WebAssetMode.EmbeddedOnly && !string.IsNullOrWhiteSpace(webPath))
        {
            string[] candidates =
            [
                Path.Combine(webPath, WebAssetRelativePath.Replace('/', Path.DirectorySeparatorChar)),
                Path.Combine(webPath, ScriptFileName)
            ];

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                try
                {
                    var bytes = File.ReadAllBytes(candidate);
                    var webVer = GetScriptHeaderVersion(bytes);
                    var useWeb = config.WebAssetMode == WebAssetMode.PreferWeb
                        || (config.WebAssetMode == WebAssetMode.Auto
                            && webVer is not null
                            && CompareVersions(webVer, embeddedVersion) > 0);

                    if (useWeb)
                    {
                        var verStr = webVer?.ToString() ?? embeddedVersionFallback;
                        var ticks = File.GetLastWriteTimeUtc(candidate).Ticks;
                        return new ResolvedWebScript(
                            bytes,
                            $"{verStr}-web",
                            $"\"ms-js-web-{verStr}-{ticks}\"",
                            "web",
                            NoCache: true);
                    }

                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger?.LogDebug(ex, "MultiSource 无法读取 Web 目录脚本: {Path}", candidate);
                }
            }
        }

        var versionTag = embeddedVersion?.ToString() ?? embeddedVersionFallback;
        return new ResolvedWebScript(
            embeddedBytes,
            versionTag,
            $"\"ms-js-{versionTag}\"",
            "embedded",
            NoCache: false);
    }

    internal static bool TryRewriteVirtualItemGet(HttpContext context, string path, NstrmIndexService indexService)
        => TryRewriteRouteId(context, path, ItemGetPathRegex(), indexService);

    internal static bool TryRewriteVirtualItemImages(HttpContext context, string path, NstrmIndexService indexService)
        => TryRewriteRouteId(context, path, ItemImagesPathRegex(), indexService);

    internal static bool TryRewriteMediaSegments(HttpContext context, string path, NstrmIndexService indexService)
        => TryRewriteRouteId(context, path, MediaSegmentsPathRegex(), indexService);

    internal static bool TryRewriteIntroSkipper(HttpContext context, string path, NstrmIndexService indexService)
        => TryRewriteRouteId(context, path, IntroSkipperPathRegex(), indexService);

    internal static bool TryRewriteTrickplay(HttpContext context, string path, NstrmIndexService indexService)
    {
        var match = TrickplayPathRegex().Match(path);
        if (!match.Success)
        {
            return false;
        }

        var rewritten = false;
        var idGroup = match.Groups[2];
        if (indexService.TryGetMirrorBySourceId(idGroup.Value, out var routeMirror))
        {
            context.Request.Path = string.Concat(path.AsSpan(0, idGroup.Index), routeMirror.OwnerVersionId.ToString("N"), path.AsSpan(idGroup.Index + idGroup.Length));
            rewritten = true;
        }

        var rawQuery = context.Request.QueryString.Value;
        if (!string.IsNullOrEmpty(rawQuery))
        {
            var queryDict = QueryHelpers.ParseQuery(rawQuery);
            var msId = GetFirstValue(queryDict, "MediaSourceId");
            if (!string.IsNullOrEmpty(msId) && indexService.TryGetMirrorBySourceId(msId, out var queryMirror))
            {
                SetQueryValue(queryDict, "MediaSourceId", queryMirror.OwnerVersionId.ToString("N"));
                context.Request.QueryString = RebuildQueryString(queryDict);
                rewritten = true;
            }
        }

        return rewritten;
    }

    private static bool TryRewriteRouteId(HttpContext context, string path, Regex regex, NstrmIndexService indexService)
    {
        var match = regex.Match(path);
        if (!match.Success)
        {
            return false;
        }

        var group = match.Groups[2];
        if (!indexService.TryGetMirrorBySourceId(group.Value, out var mirror))
        {
            return false;
        }

        var rewritten = string.Concat(path.AsSpan(0, group.Index), mirror.OwnerVersionId.ToString("N"), path.AsSpan(group.Index + group.Length));
        context.Request.Path = rewritten;
        return true;
    }

    private Task ServeScriptAsync(HttpContext context, Configuration config)
    {
        var resolved = ResolveWebScript(appPaths.WebPath, config, EmbeddedScriptBytes.Value, ScriptVersion, logger);
        context.Response.Headers["X-MultiSource-Web-Source"] = resolved.SourceKind;
        context.Response.Headers["X-MultiSource-Web-Version"] = resolved.VersionTag;
        context.Response.Headers.CacheControl = resolved.NoCache ? "no-cache" : "public, max-age=3600";
        context.Response.Headers.ETag = resolved.ETag;

        if (context.Request.Headers.IfNoneMatch.Any(v => string.Equals(v?.Trim(), resolved.ETag, StringComparison.Ordinal)))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/javascript; charset=utf-8";
        context.Response.ContentLength = resolved.Bytes.Length;
        return context.Response.Body.WriteAsync(resolved.Bytes, context.RequestAborted).AsTask();
    }

    private async Task InjectWebScriptAsync(HttpContext context, Configuration config)
    {
        var overridePath = config.WebAssetOverridePath?.Trim();
        var useExternalUrl = IsExternalScriptUrl(overridePath) && !File.Exists(overridePath!);
        string? overrideUrl = useExternalUrl ? overridePath : null;
        string versionTag;
        string etagSuffix;
        if (useExternalUrl)
        {
            versionTag = ScriptVersion;
            etagSuffix = $"-ms-ovr-{StringComparer.Ordinal.GetHashCode(overridePath!):x}";
        }
        else
        {
            var resolved = ResolveWebScript(appPaths.WebPath, config, EmbeddedScriptBytes.Value, ScriptVersion, logger);
            versionTag = resolved.VersionTag;
            etagSuffix = $"-ms{resolved.VersionTag}";
        }

        var originalAcceptEncoding = context.Request.Headers.AcceptEncoding;
        var originalIfNoneMatch = context.Request.Headers.IfNoneMatch;

        // Ensure downstream static file middleware returns plain HTML so we can inject safely.
        context.Request.Headers.AcceptEncoding = "identity";

        if (!string.IsNullOrEmpty(originalIfNoneMatch))
        {
            var stripped = originalIfNoneMatch.ToString().Replace(etagSuffix, "", StringComparison.Ordinal);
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
            if (!rawEtag.Contains(etagSuffix, StringComparison.Ordinal))
            {
                var updatedEtag = rawEtag.EndsWith('"')
                    ? rawEtag[..^1] + etagSuffix + "\""
                    : rawEtag + etagSuffix;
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
        var injected = InjectScriptTag(html, versionTag, overrideUrl);
        var outputBytes = Utf8NoBom.GetBytes(injected);

        context.Response.ContentLength = outputBytes.Length;
        await originalBody.WriteAsync(outputBytes, context.RequestAborted).ConfigureAwait(false);
    }

    internal static string InjectScriptTag(string html, string version, string? overrideUrl = null)
    {
        if (html.Contains(ScriptFileName, StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var src = !string.IsNullOrWhiteSpace(overrideUrl)
            ? overrideUrl.Trim()
            : $"{ScriptFileName}?v={Uri.EscapeDataString(version)}";
        var tag = $"<script defer src=\"{WebUtility.HtmlEncode(src)}\"></script>";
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
