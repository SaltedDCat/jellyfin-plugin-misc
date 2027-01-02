using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WebDavProxy;

public sealed partial class WebDavProxyService : IDisposable
{
    public const string RoutePrefix = "/WebDavProxy";
    private const int MaxRedirects = 5;
    private const int StreamBufferSize = 65536;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static readonly FrozenSet<string> SupportedMethods = new[]
    {
        "GET", "HEAD", "OPTIONS", "PUT", "POST", "DELETE", "PATCH",
        "PROPFIND", "PROPPATCH", "MKCOL", "COPY", "MOVE",
        "LOCK", "UNLOCK", "REPORT", "MKCALENDAR", "SEARCH", "ORDERPATCH"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string AllowHeaderValue = string.Join(", ", SupportedMethods.Order(StringComparer.Ordinal));

    private static readonly FrozenSet<string> StrippedRequestHeaders = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Host", "Expect", "Cookie", "Origin", "Referer",
        "X-Emby-Token", "X-MediaBrowser-Token"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> StrippedResponseHeaders = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Set-Cookie"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ContentHeaderNames = new[]
    {
        "Allow", "Content-Disposition", "Content-Encoding", "Content-Language",
        "Content-Length", "Content-Location", "Content-MD5", "Content-Range",
        "Content-Type", "Expires", "Last-Modified"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly ILogger<WebDavProxyService>? _logger;
    private readonly bool _disposeClient;

    public WebDavProxyService(ILogger<WebDavProxyService>? logger = null)
    {
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _disposeClient = true;
    }

    internal WebDavProxyService(HttpMessageHandler handler, ILogger<WebDavProxyService>? logger = null)
    {
        _logger = logger;
        _httpClient = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _disposeClient = true;
    }

    public void Dispose()
    {
        if (_disposeClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static bool MatchesPrefix(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (!value.StartsWith(RoutePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return value.Length == RoutePrefix.Length || value[RoutePrefix.Length] == '/';
    }

    internal static bool IsValidRouteName(string? name)
        => !string.IsNullOrEmpty(name) && RouteNameRegex().IsMatch(name);

    internal static bool TryNormalizeUpstream(string? raw, out Uri baseUri)
    {
        baseUri = null!;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Query) ||
            !string.IsNullOrEmpty(parsed.Fragment))
        {
            return false;
        }

        var path = GetEscapedAbsolutePath(parsed);
        if (!path.EndsWith('/'))
        {
            path += "/";
        }

        var schemePort = parsed.IsDefaultPort ? "" : $":{parsed.Port}";
        var normalized = $"{parsed.Scheme}://{parsed.Host}{schemePort}{path}";
        return Uri.TryCreate(normalized, UriKind.Absolute, out baseUri!);
    }

    internal async Task HandleAsync(HttpContext context, Configuration config)
    {
        if (!config.Enabled)
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound, "WebDAV proxy is disabled.");
            return;
        }

        var method = context.Request.Method;
        if (!SupportedMethods.Contains(method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = AllowHeaderValue;
            return;
        }

        if (HasUnsafePath(context))
        {
            await WriteStatusAsync(context, StatusCodes.Status400BadRequest, "Invalid path.");
            return;
        }

        if (!TryExtractRouteAndSubPath(context.Request.Path, out var routeName, out var subPath))
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound, "WebDAV route not found.");
            return;
        }

        var route = config.Routes?.FirstOrDefault(r =>
            r is not null &&
            r.Enabled &&
            string.Equals(r.Name, routeName, StringComparison.OrdinalIgnoreCase));

        if (route is null || !TryNormalizeUpstream(route.UpstreamUrl, out var upstreamBase))
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound, "WebDAV route not found.");
            return;
        }

        if (subPath.StartsWith('/'))
        {
            await WriteStatusAsync(context, StatusCodes.Status400BadRequest, "Invalid path.");
            return;
        }

        if (!TryBuildUpstreamUri(upstreamBase, subPath, context.Request.QueryString, out var targetUri))
        {
            await WriteStatusAsync(context, StatusCodes.Status400BadRequest, "Invalid upstream target.");
            return;
        }

        if (route.ManagedCredentials)
        {
            var requireProxyAuth = !string.IsNullOrEmpty(route.ProxyUsername) || !string.IsNullOrEmpty(route.ProxyPassword);
            if (requireProxyAuth && !VerifyBasicAuth(context.Request.Headers.Authorization, route.ProxyUsername, route.ProxyPassword))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"WebDAV Proxy\", charset=\"UTF-8\"";
                return;
            }
        }

        string? rewrittenDestination = null;
        if (context.Request.Headers.TryGetValue("Destination", out var destinationValues) && destinationValues.Count > 0)
        {
            var rawDestination = destinationValues.ToString();
            if (!TryRewriteDestination(rawDestination, context.Request.PathBase, route.Name, upstreamBase, context.Request.Host, out var destUri))
            {
                await WriteStatusAsync(context, StatusCodes.Status400BadRequest, "Invalid Destination header.");
                return;
            }

            rewrittenDestination = destUri.AbsoluteUri;
        }

        var maxRequestBodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxRequestBodySizeFeature is { IsReadOnly: false })
        {
            maxRequestBodySizeFeature.MaxRequestBodySize = null;
        }

        var timeoutSeconds = Math.Clamp(config.TimeoutSeconds <= 0 ? 30 : config.TimeoutSeconds, 1, 300);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var ct = timeoutCts.Token;

        var isPropfindRewrite = route.RewritePropfindHref &&
                                string.Equals(method, "PROPFIND", StringComparison.OrdinalIgnoreCase);
        var isSafeRedirectMethod = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

        var currentUri = targetUri;
        var attachBody = ShouldAttachRequestBody(context.Request, method);
        HttpResponseMessage? upstreamResponse = null;

        try
        {
            for (var hop = 0; ; hop++)
            {
                using var upstreamRequest = BuildUpstreamRequest(
                    context.Request,
                    method,
                    currentUri,
                    route,
                    rewrittenDestination,
                    suppressAcceptEncoding: isPropfindRewrite,
                    attachBody: attachBody && hop == 0);

                upstreamResponse = await _httpClient.SendAsync(
                    upstreamRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct);

                var statusCode = (int)upstreamResponse.StatusCode;
                if (!IsRedirectStatus(statusCode))
                {
                    break;
                }

                var locationHeader = upstreamResponse.Headers.Location;
                if (locationHeader is null)
                {
                    upstreamResponse.Dispose();
                    upstreamResponse = null;
                    await WriteStatusAsync(context, StatusCodes.Status502BadGateway, "Upstream redirect missing Location header.");
                    return;
                }

                var resolvedLocation = locationHeader.IsAbsoluteUri
                    ? locationHeader
                    : new Uri(currentUri, locationHeader);

                if (!IsSameOrigin(resolvedLocation, upstreamBase))
                {
                    _logger?.LogWarning("Blocked cross-origin redirect from {Route} to {Host}", route.Name, resolvedLocation.Host);
                    upstreamResponse.Dispose();
                    upstreamResponse = null;
                    await WriteStatusAsync(context, StatusCodes.Status502BadGateway, "Blocked cross-origin redirect.");
                    return;
                }

                if (isSafeRedirectMethod)
                {
                    if (hop >= MaxRedirects)
                    {
                        upstreamResponse.Dispose();
                        upstreamResponse = null;
                        await WriteStatusAsync(context, StatusCodes.Status502BadGateway, "Too many upstream redirects.");
                        return;
                    }

                    upstreamResponse.Dispose();
                    upstreamResponse = null;
                    currentUri = resolvedLocation;
                    continue;
                }

                if (!TryMapUpstreamUriToProxyPath(resolvedLocation, upstreamBase, context.Request.PathBase, route.Name, out var proxyLocation))
                {
                    upstreamResponse.Dispose();
                    upstreamResponse = null;
                    await WriteStatusAsync(context, StatusCodes.Status502BadGateway, "Upstream redirect escaped route base path.");
                    return;
                }

                await WriteUpstreamResponseAsync(context, upstreamResponse, method, route, upstreamBase, isPropfindRewrite, proxyLocation, ct);
                return;
            }

            await WriteUpstreamResponseAsync(context, upstreamResponse, method, route, upstreamBase, isPropfindRewrite, rewrittenLocation: null, ct);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected; abort quietly.
        }
        catch (OperationCanceledException)
        {
            if (!context.Response.HasStarted)
            {
                await WriteStatusAsync(context, StatusCodes.Status504GatewayTimeout, "Upstream request timed out.");
            }
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "Upstream request failed for route {Route}", route.Name);
            if (!context.Response.HasStarted)
            {
                await WriteStatusAsync(context, StatusCodes.Status502BadGateway, "Upstream request failed.");
            }
        }
        finally
        {
            upstreamResponse?.Dispose();
        }
    }

    internal async Task<TestResult> TestUpstreamAsync(
        string? upstreamUrl,
        bool managedCredentials,
        string? upstreamUsername,
        string? upstreamPassword,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeUpstream(upstreamUrl, out var upstreamBase))
        {
            return new TestResult(false, Plugin.T(
                "Invalid upstream URL: must use http/https without credentials, query parameters, or fragments.",
                "上游地址无效：必须为 http/https 且不包含账号密码、查询参数或片段。"));
        }

        var effectiveTimeout = Math.Clamp(timeoutSeconds <= 0 ? 15 : timeoutSeconds, 1, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeout));

        var currentUri = upstreamBase;
        var authHeader = managedCredentials && (!string.IsNullOrEmpty(upstreamUsername) || !string.IsNullOrEmpty(upstreamPassword))
            ? BuildBasicAuthHeader(upstreamUsername ?? "", upstreamPassword ?? "")
            : null;

        try
        {
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Options, currentUri);
                if (authHeader is not null)
                {
                    request.Headers.TryAddWithoutValidation("Authorization", authHeader);
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                var status = (int)response.StatusCode;
                if (IsRedirectStatus(status))
                {
                    var location = response.Headers.Location;
                    if (location is null)
                    {
                        return new TestResult(false, Plugin.T(
                            $"Upstream returned HTTP {status} redirect without a Location header.",
                            $"上游返回 {status} 重定向但缺少 Location 头。"));
                    }

                    var target = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    if (!IsSameOrigin(target, upstreamBase))
                    {
                        return new TestResult(false, Plugin.T(
                            $"Upstream returned a cross-origin redirect ({target.Host}), which was blocked.",
                            $"上游返回跨域重定向（{target.Host}），已拦截。"));
                    }

                    if (hop >= MaxRedirects)
                    {
                        return new TestResult(false, Plugin.T(
                            $"Exceeded maximum same-origin redirects ({MaxRedirects}).",
                            $"同域重定向次数超过上限（{MaxRedirects}）。"));
                    }

                    currentUri = target;
                    continue;
                }

                var dav = response.Headers.TryGetValues("DAV", out var davValues) ? string.Join(", ", davValues) : "";
                var allow = response.Content.Headers.Allow.Count > 0
                    ? string.Join(", ", response.Content.Headers.Allow)
                    : (response.Headers.TryGetValues("Allow", out var allowValues) ? string.Join(", ", allowValues) : "");

                var details = new List<string> { $"HTTP {status}" };
                if (!string.IsNullOrEmpty(dav))
                {
                    details.Add($"DAV: {dav}");
                }
                if (!string.IsNullOrEmpty(allow))
                {
                    details.Add($"Allow: {allow}");
                }

                var summary = string.Join(" · ", details);
                if (status == 401)
                {
                    return new TestResult(false, Plugin.T(
                        $"Authentication failed ({summary}). Check the upstream credentials or managed credential settings.",
                        $"认证失败（{summary}），请检查上游账号密码或托管凭据设置。"));
                }
                if (status == 403)
                {
                    return new TestResult(false, Plugin.T(
                        $"Access denied ({summary}).",
                        $"访问被拒绝（{summary}）。"));
                }
                if (status >= 200 && status < 400)
                {
                    return new TestResult(true, Plugin.T(
                        $"Connection succeeded ({summary}).",
                        $"连接成功（{summary}）。"));
                }

                return new TestResult(false, Plugin.T(
                    $"Upstream returned an unexpected status ({summary}).",
                    $"上游返回异常状态（{summary}）。"));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TestResult(false, Plugin.T(
                $"Connection timed out ({effectiveTimeout}s).",
                $"连接超时（{effectiveTimeout}s）。"));
        }
        catch (HttpRequestException ex)
        {
            return new TestResult(false, Plugin.T(
                $"Connection failed: {ex.Message}",
                $"连接失败：{ex.Message}"));
        }
    }

    internal static bool HasUnsafePath(HttpContext context)
    {
        var decoded = context.Request.Path.Value;
        if (!string.IsNullOrEmpty(decoded) && ContainsUnsafeSegments(decoded, unescape: false))
        {
            return true;
        }

        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!string.IsNullOrEmpty(rawTarget))
        {
            var pathPart = rawTarget;
            var qIndex = pathPart.IndexOfAny(['?', '#']);
            if (qIndex >= 0)
            {
                pathPart = pathPart[..qIndex];
            }

            if (ContainsUnsafeSegments(pathPart, unescape: true))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsUnsafeSegments(string path, bool unescape)
    {
        if (path.Contains('\\') || path.Contains('\0'))
        {
            return true;
        }

        foreach (var rawSegment in path.Split('/'))
        {
            if (rawSegment.Length == 0)
            {
                continue;
            }

            if (rawSegment == "..")
            {
                return true;
            }

            if (unescape)
            {
                string decoded;
                try
                {
                    decoded = Uri.UnescapeDataString(rawSegment);
                }
                catch (UriFormatException)
                {
                    return true;
                }

                if (decoded == ".." || decoded.Contains('\\') || decoded.Contains('\0') || decoded.Contains('/'))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool TryExtractRouteAndSubPath(PathString path, out string routeName, out string subPath)
    {
        routeName = "";
        subPath = "";

        var escaped = path.ToUriComponent();
        if (!escaped.StartsWith(RoutePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (escaped.Length <= RoutePrefix.Length || escaped[RoutePrefix.Length] != '/')
        {
            return false;
        }

        var afterPrefix = escaped[(RoutePrefix.Length + 1)..];
        if (afterPrefix.Length == 0)
        {
            return false;
        }

        var slashIndex = afterPrefix.IndexOf('/');
        if (slashIndex < 0)
        {
            routeName = afterPrefix;
            subPath = "";
        }
        else
        {
            routeName = afterPrefix[..slashIndex];
            subPath = afterPrefix[(slashIndex + 1)..];
        }

        return IsValidRouteName(routeName);
    }

    internal static bool TryBuildUpstreamUri(Uri upstreamBase, string subPath, QueryString query, out Uri targetUri)
    {
        targetUri = null!;
        if (subPath.StartsWith('/'))
        {
            return false;
        }

        Uri combined;
        if (string.IsNullOrEmpty(subPath))
        {
            combined = upstreamBase;
        }
        else if (!Uri.TryCreate(upstreamBase, subPath, out combined!))
        {
            return false;
        }

        if (query.HasValue)
        {
            var builder = new UriBuilder(combined)
            {
                Query = query.ToUriComponent().TrimStart('?')
            };
            combined = builder.Uri;
        }

        if (!IsSameOrigin(combined, upstreamBase))
        {
            return false;
        }

        if (!combined.AbsolutePath.StartsWith(upstreamBase.AbsolutePath, StringComparison.Ordinal))
        {
            return false;
        }

        targetUri = combined;
        return true;
    }

    internal static bool TryRewriteDestination(
        string rawDestination,
        PathString pathBase,
        string routeName,
        Uri upstreamBase,
        HostString requestHost,
        out Uri rewritten)
    {
        rewritten = null!;
        if (string.IsNullOrWhiteSpace(rawDestination))
        {
            return false;
        }

        var trimmed = rawDestination.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('\0'))
        {
            return false;
        }

        string pathPart;
        if (!trimmed.StartsWith('/') && Uri.TryCreate(trimmed, UriKind.Absolute, out var absUri))
        {
            if (absUri.Scheme != Uri.UriSchemeHttp && absUri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            if (requestHost.HasValue && !string.Equals(absUri.Host, requestHost.Host, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            pathPart = GetEscapedAbsolutePath(absUri);
        }
        else
        {
            if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            var qIndex = trimmed.IndexOfAny(['?', '#']);
            pathPart = qIndex >= 0 ? trimmed[..qIndex] : trimmed;
        }

        if (ContainsUnsafeSegments(pathPart, unescape: true))
        {
            return false;
        }

        var basePrefix = $"{pathBase.ToUriComponent()}{RoutePrefix}/{routeName}";
        string destSubPath;
        if (string.Equals(pathPart, basePrefix, StringComparison.OrdinalIgnoreCase))
        {
            destSubPath = "";
        }
        else if (pathPart.StartsWith(basePrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            destSubPath = pathPart[(basePrefix.Length + 1)..];
        }
        else
        {
            return false;
        }

        return TryBuildUpstreamUri(upstreamBase, destSubPath, QueryString.Empty, out rewritten);
    }

    internal static bool TryMapUpstreamUriToProxyPath(
        Uri upstreamTarget,
        Uri upstreamBase,
        PathString pathBase,
        string routeName,
        out string proxyLocation)
    {
        proxyLocation = "";
        if (!IsSameOrigin(upstreamTarget, upstreamBase))
        {
            return false;
        }

        var targetPath = GetEscapedAbsolutePath(upstreamTarget);
        var basePath = GetEscapedAbsolutePath(upstreamBase);
        var basePathNoSlash = basePath.TrimEnd('/');

        string relative;
        if (targetPath.StartsWith(basePath, StringComparison.Ordinal))
        {
            relative = targetPath[basePath.Length..];
        }
        else if (basePathNoSlash.Length > 0 && string.Equals(targetPath, basePathNoSlash, StringComparison.Ordinal))
        {
            relative = "";
        }
        else
        {
            return false;
        }

        var suffix = upstreamTarget.GetComponents(UriComponents.Query | UriComponents.Fragment, UriFormat.UriEscaped);
        if (upstreamTarget.Query.Length > 0)
        {
            suffix = "?" + upstreamTarget.GetComponents(UriComponents.Query, UriFormat.UriEscaped) +
                     (upstreamTarget.Fragment.Length > 0 ? "#" + upstreamTarget.GetComponents(UriComponents.Fragment, UriFormat.UriEscaped) : "");
        }
        else if (upstreamTarget.Fragment.Length > 0)
        {
            suffix = "#" + upstreamTarget.GetComponents(UriComponents.Fragment, UriFormat.UriEscaped);
        }
        else
        {
            suffix = "";
        }

        proxyLocation = $"{pathBase.ToUriComponent()}{RoutePrefix}/{routeName}/{relative}{suffix}";
        return true;
    }

    internal static bool VerifyBasicAuth(string? authorizationHeader, string expectedUser, string expectedPass)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return false;
        }

        const string scheme = "Basic ";
        if (!authorizationHeader.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var encoded = authorizationHeader[scheme.Length..].Trim();
        byte[] decodedBytes;
        try
        {
            decodedBytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return false;
        }

        var decoded = Encoding.UTF8.GetString(decodedBytes);
        var separator = decoded.IndexOf(':');
        if (separator < 0)
        {
            return false;
        }

        var actualUser = decoded[..separator];
        var actualPass = decoded[(separator + 1)..];

        var userMatch = FixedTimeEqualsUtf8(actualUser, expectedUser);
        var passMatch = FixedTimeEqualsUtf8(actualPass, expectedPass);
        return userMatch & passMatch;
    }

    internal static string BuildBasicAuthHeader(string username, string password)
        => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var hashA = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        var hashB = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(hashA, hashB);
    }

    internal static byte[] RewritePropfindXml(
        byte[] xmlBytes,
        Uri upstreamBase,
        PathString pathBase,
        string routeName)
    {
        try
        {
            using var input = new MemoryStream(xmlBytes, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var reader = XmlReader.Create(input, settings);
            var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);

            var basePath = GetEscapedAbsolutePath(upstreamBase);
            var basePathNoSlash = basePath.TrimEnd('/');
            var proxyPrefix = $"{pathBase.ToUriComponent()}{RoutePrefix}/{routeName}/";
            var changed = false;

            foreach (var element in document.Descendants())
            {
                if (!string.Equals(element.Name.LocalName, "href", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawValue = element.Value;
                if (string.IsNullOrWhiteSpace(rawValue))
                {
                    continue;
                }

                var trimmed = rawValue.Trim();
                if (TryRewriteHrefValue(trimmed, upstreamBase, basePath, basePathNoSlash, proxyPrefix, out var rewritten))
                {
                    element.Value = rewritten;
                    changed = true;
                }
            }

            if (!changed)
            {
                return xmlBytes;
            }

            using var output = new MemoryStream();
            var writerSettings = new XmlWriterSettings
            {
                Encoding = Utf8NoBom,
                Indent = false,
                OmitXmlDeclaration = document.Declaration is null
            };
            using (var writer = XmlWriter.Create(output, writerSettings))
            {
                document.Save(writer);
            }

            return output.ToArray();
        }
        catch (XmlException)
        {
            return xmlBytes;
        }
    }

    private static bool TryRewriteHrefValue(
        string value,
        Uri upstreamBase,
        string basePath,
        string basePathNoSlash,
        string proxyPrefix,
        out string rewritten)
    {
        rewritten = value;

        if (Uri.TryCreate(value, UriKind.Absolute, out var absUri) &&
            (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
        {
            if (!IsSameOrigin(absUri, upstreamBase))
            {
                return false;
            }

            var path = GetEscapedAbsolutePath(absUri);
            string relative;
            if (path.StartsWith(basePath, StringComparison.Ordinal))
            {
                relative = path[basePath.Length..];
            }
            else if (basePathNoSlash.Length > 0 && string.Equals(path, basePathNoSlash, StringComparison.Ordinal))
            {
                relative = "";
            }
            else
            {
                return false;
            }

            var tail = "";
            if (absUri.Query.Length > 0)
            {
                tail += "?" + absUri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
            }
            if (absUri.Fragment.Length > 0)
            {
                tail += "#" + absUri.GetComponents(UriComponents.Fragment, UriFormat.UriEscaped);
            }

            rewritten = proxyPrefix + relative + tail;
            return true;
        }

        if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal))
        {
            if (value.StartsWith(basePath, StringComparison.Ordinal))
            {
                rewritten = proxyPrefix + value[basePath.Length..];
                return true;
            }

            if (basePathNoSlash.Length > 0 && value.StartsWith(basePathNoSlash, StringComparison.Ordinal))
            {
                var rest = value[basePathNoSlash.Length..];
                if (rest.Length == 0 || rest[0] == '?' || rest[0] == '#')
                {
                    rewritten = proxyPrefix + rest;
                    return true;
                }
            }
        }

        return false;
    }

    private static HttpRequestMessage BuildUpstreamRequest(
        HttpRequest incoming,
        string method,
        Uri targetUri,
        ProxyRoute route,
        string? rewrittenDestination,
        bool suppressAcceptEncoding,
        bool attachBody)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), targetUri);

        if (attachBody)
        {
            request.Content = new StreamContent(incoming.Body);
        }

        var dynamicHopByHop = CollectConnectionTokens(incoming.Headers.Connection);

        foreach (var header in incoming.Headers)
        {
            var name = header.Key;
            if (StrippedRequestHeaders.Contains(name) || dynamicHopByHop.Contains(name))
            {
                continue;
            }

            if (route.ManagedCredentials && string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (suppressAcceptEncoding && string.Equals(name, "Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, "Destination", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ContentHeaderNames.Contains(name))
            {
                if (request.Content is not null)
                {
                    if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) &&
                        incoming.Headers.ContainsKey("Transfer-Encoding"))
                    {
                        continue;
                    }

                    request.Content.Headers.TryAddWithoutValidation(name, header.Value.ToArray());
                }

                continue;
            }

            request.Headers.TryAddWithoutValidation(name, header.Value.ToArray());
        }

        if (rewrittenDestination is not null)
        {
            request.Headers.TryAddWithoutValidation("Destination", rewrittenDestination);
        }

        if (route.ManagedCredentials && (!string.IsNullOrEmpty(route.UpstreamUsername) || !string.IsNullOrEmpty(route.UpstreamPassword)))
        {
            request.Headers.TryAddWithoutValidation("Authorization", BuildBasicAuthHeader(route.UpstreamUsername, route.UpstreamPassword));
        }

        return request;
    }

    private static async Task WriteUpstreamResponseAsync(
        HttpContext context,
        HttpResponseMessage upstreamResponse,
        string method,
        ProxyRoute route,
        Uri upstreamBase,
        bool isPropfindRewrite,
        string? rewrittenLocation,
        CancellationToken ct)
    {
        var statusCode = (int)upstreamResponse.StatusCode;
        context.Response.StatusCode = statusCode;

        var dynamicHopByHop = upstreamResponse.Headers.TryGetValues("Connection", out var connValues)
            ? CollectConnectionTokens(connValues)
            : FrozenSet<string>.Empty;

        var shouldRewritePropfindBody = isPropfindRewrite &&
                                        statusCode == StatusCodes.Status207MultiStatus &&
                                        IsUncompressedXml(upstreamResponse.Content.Headers);

        foreach (var header in upstreamResponse.Headers)
        {
            if (StrippedResponseHeaders.Contains(header.Key) || dynamicHopByHop.Contains(header.Key))
            {
                continue;
            }

            if (route.ManagedCredentials && string.Equals(header.Key, "WWW-Authenticate", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rewrittenLocation is not null && string.Equals(header.Key, "Location", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            context.Response.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in upstreamResponse.Content.Headers)
        {
            if (StrippedResponseHeaders.Contains(header.Key) || dynamicHopByHop.Contains(header.Key))
            {
                continue;
            }

            if (shouldRewritePropfindBody && string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            context.Response.Headers[header.Key] = header.Value.ToArray();
        }

        if (rewrittenLocation is not null)
        {
            context.Response.Headers.Location = rewrittenLocation;
        }

        if (string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase) ||
            statusCode == StatusCodes.Status204NoContent ||
            statusCode == StatusCodes.Status304NotModified)
        {
            return;
        }

        if (shouldRewritePropfindBody)
        {
            var rawBytes = await upstreamResponse.Content.ReadAsByteArrayAsync(ct);
            var rewrittenBytes = RewritePropfindXml(rawBytes, upstreamBase, context.Request.PathBase, route.Name);
            context.Response.ContentLength = rewrittenBytes.Length;
            await context.Response.Body.WriteAsync(rewrittenBytes, ct);
            return;
        }

        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await using var upstreamStream = await upstreamResponse.Content.ReadAsStreamAsync(ct);
        await upstreamStream.CopyToAsync(context.Response.Body, StreamBufferSize, ct);
    }

    private static bool IsUncompressedXml(HttpContentHeaders headers)
    {
        var mediaType = headers.ContentType?.MediaType;
        if (string.IsNullOrEmpty(mediaType) || !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (headers.ContentEncoding.Count == 0)
        {
            return true;
        }

        return headers.ContentEncoding.All(enc => string.Equals(enc, "identity", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldAttachRequestBody(HttpRequest request, string method)
    {
        if (request.Body == Stream.Null)
        {
            return false;
        }

        if (request.ContentLength is > 0)
        {
            return true;
        }

        if (request.Headers.ContainsKey("Transfer-Encoding"))
        {
            return true;
        }

        if (request.ContentLength == 0)
        {
            return false;
        }

        return !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRedirectStatus(int statusCode)
        => statusCode is 301 or 302 or 303 or 307 or 308;

    private static string GetEscapedAbsolutePath(Uri uri)
    {
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static bool IsSameOrigin(Uri a, Uri b)
        => string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
           a.Port == b.Port;

    private static FrozenSet<string> CollectConnectionTokens(IEnumerable<string?> values)
    {
        HashSet<string>? set = null;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                set ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(part);
            }
        }

        return set is null ? FrozenSet<string>.Empty : set.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task WriteStatusAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        var bytes = Utf8NoBom.GetBytes(message);
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    public sealed record TestResult(bool Success, string Message);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex RouteNameRegex();
}
