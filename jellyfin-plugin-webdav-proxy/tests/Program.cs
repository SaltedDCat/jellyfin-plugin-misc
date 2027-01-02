using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Jellyfin.Plugin.WebDavProxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception("Assertion failed: " + message);
    }
}

static (DefaultHttpContext Ctx, MemoryStream Body) CreateContext(
    string method,
    string path,
    string pathBase = "",
    string query = "",
    string host = "jf.example.com",
    byte[]? body = null,
    string? rawTarget = null)
{
    var ctx = new DefaultHttpContext();
    ctx.Request.Method = method;
    ctx.Request.Scheme = "https";
    ctx.Request.Host = new HostString(host);
    ctx.Request.PathBase = new PathString(pathBase);
    ctx.Request.Path = new PathString(path);
    ctx.Request.QueryString = new QueryString(query);
    if (rawTarget is not null)
    {
        ctx.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget;
    }

    if (body is not null)
    {
        ctx.Request.Body = new MemoryStream(body);
        ctx.Request.ContentLength = body.Length;
    }

    var respBody = new MemoryStream();
    ctx.Response.Body = respBody;
    return (ctx, respBody);
}

static async Task RunUnitTestsAsync()
{
    var handler = new StubHandler();
    using var service = new WebDavProxyService(handler);

    var passRoute = new ProxyRoute
    {
        Name = "pass",
        Enabled = true,
        UpstreamUrl = "https://dav.example.com/dav",
        ManagedCredentials = false,
        RewritePropfindHref = true
    };
    var managedRoute = new ProxyRoute
    {
        Name = "managed",
        Enabled = true,
        UpstreamUrl = "https://dav.example.com/dav/",
        ManagedCredentials = true,
        ProxyUsername = "front",
        ProxyPassword = "secret",
        UpstreamUsername = "real-user",
        UpstreamPassword = "real-pass",
        RewritePropfindHref = true
    };
    var managedOpenRoute = new ProxyRoute
    {
        Name = "managed-open",
        Enabled = true,
        UpstreamUrl = "https://dav.example.com/dav/",
        ManagedCredentials = true,
        ProxyUsername = "",
        ProxyPassword = "",
        UpstreamUsername = "real-user",
        UpstreamPassword = "real-pass",
        RewritePropfindHref = true
    };
    var disabledRoute = new ProxyRoute
    {
        Name = "off",
        Enabled = false,
        UpstreamUrl = "https://dav.example.com/dav/"
    };
    var config = new Configuration
    {
        Enabled = true,
        TimeoutSeconds = 10,
        Routes = [passRoute, managedRoute, managedOpenRoute, disabledRoute]
    };

    // 1. Disabled plugin, unknown/disabled/invalid route, path traversal
    {
        var (ctx, _) = CreateContext("GET", "/WebDavProxy/pass/a.json");
        await service.HandleAsync(ctx, new Configuration { Enabled = false, Routes = [passRoute] });
        Assert(ctx.Response.StatusCode == 404 && handler.Calls == 0, "Disabled plugin should return 404");

        (ctx, _) = CreateContext("GET", "/WebDavProxy/unknown/a.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 404 && handler.Calls == 0, "Unknown route should return 404");

        (ctx, _) = CreateContext("GET", "/WebDavProxy/off/a.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 404 && handler.Calls == 0, "Disabled route should return 404");

        (ctx, _) = CreateContext("GET", "/WebDavProxy/bad!name/a.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 404 && handler.Calls == 0, "Invalid route name should return 404");

        (ctx, _) = CreateContext("GET", "/WebDavProxy/pass/../secret.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 400 && handler.Calls == 0, "Path traversal '..' should return 400");

        (ctx, _) = CreateContext("GET", "/WebDavProxy/pass/sub%2e%2e/../secret.json", rawTarget: "/WebDavProxy/pass/%2e%2e/secret.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 400 && handler.Calls == 0, "Encoded traversal should return 400");

        (ctx, _) = CreateContext("GET", "/WebDavProxy/pass/a\\b.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 400 && handler.Calls == 0, "Backslash should return 400");
    }

    // 2. Pass-through mode: Authorization & WWW-Authenticate forwarded, Cookie/Origin/X-Emby-Token stripped, gzip & ETag/304 preserved
    {
        byte[] gzipped;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
            {
                gz.Write(Encoding.UTF8.GetBytes("{\"ok\":true}"));
            }
            gzipped = ms.ToArray();
        }

        handler.Reset();
        handler.Respond = req =>
        {
            Assert(req.RequestUri!.AbsoluteUri == "https://dav.example.com/dav/item%201.json?v=1", "Unexpected upstream URI: " + req.RequestUri);
            Assert(req.Headers.Authorization?.ToString() == "Basic Y2xpZW50OnBhc3M=", "Expected client Authorization forwarded");
            Assert(!req.Headers.Contains("Cookie"), "Cookie must be stripped");
            Assert(!req.Headers.Contains("Origin"), "Origin must be stripped");
            Assert(!req.Headers.Contains("Referer"), "Referer must be stripped");
            Assert(!req.Headers.Contains("X-Emby-Token"), "X-Emby-Token must be stripped");
            Assert(req.Headers.AcceptEncoding.ToString().Contains("gzip"), "Accept-Encoding must be forwarded");

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(gzipped)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            resp.Content.Headers.ContentEncoding.Add("gzip");
            resp.Headers.ETag = new EntityTagHeaderValue("\"abc123\"");
            resp.Headers.Add("WWW-Authenticate", "Basic realm=\"Upstream\"");
            resp.Headers.Add("Set-Cookie", "sid=evil");
            return resp;
        };

        var (ctx, respBody) = CreateContext("GET", "/WebDavProxy/pass/item 1.json", query: "?v=1");
        ctx.Request.Headers.Authorization = "Basic Y2xpZW50OnBhc3M=";
        ctx.Request.Headers.Cookie = "secret=1";
        ctx.Request.Headers.Origin = "https://jf.example.com";
        ctx.Request.Headers.Referer = "https://jf.example.com/web/";
        ctx.Request.Headers["X-Emby-Token"] = "jf-token";
        ctx.Request.Headers.AcceptEncoding = "gzip, br";

        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 200, "Expected 200");
        Assert(ctx.Response.Headers.ContentEncoding == "gzip", "Content-Encoding gzip should be preserved");
        Assert(ctx.Response.Headers.ETag == "\"abc123\"", "ETag should be preserved");
        Assert(ctx.Response.Headers.WWWAuthenticate.ToString().Contains("Upstream"), "WWW-Authenticate should be forwarded in pass-through mode");
        Assert(!ctx.Response.Headers.ContainsKey("Set-Cookie"), "Set-Cookie must be stripped");
        Assert(respBody.ToArray().SequenceEqual(gzipped), "Gzipped payload must pass through untouched");

        // 304 Not Modified
        handler.Reset();
        handler.Respond = req =>
        {
            Assert(req.Headers.IfNoneMatch.ToString() == "\"abc123\"", "If-None-Match must be forwarded");
            var resp = new HttpResponseMessage(HttpStatusCode.NotModified);
            resp.Headers.ETag = new EntityTagHeaderValue("\"abc123\"");
            return resp;
        };
        (ctx, respBody) = CreateContext("GET", "/WebDavProxy/pass/item.json");
        ctx.Request.Headers.IfNoneMatch = "\"abc123\"";
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 304 && respBody.Length == 0, "Expected 304 with empty body");
    }

    // 3. Managed credentials mode (Method C)
    {
        handler.Reset();
        var (ctx, _) = CreateContext("GET", "/WebDavProxy/managed/danmaku.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 401 && handler.Calls == 0, "Missing proxy auth must return 401 without calling upstream");
        Assert(ctx.Response.Headers.WWWAuthenticate.ToString().StartsWith("Basic "), "Expected Basic challenge");

        handler.Reset();
        (ctx, _) = CreateContext("GET", "/WebDavProxy/managed/danmaku.json");
        ctx.Request.Headers.Authorization = WebDavProxyService.BuildBasicAuthHeader("front", "wrong");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 401 && handler.Calls == 0, "Wrong proxy auth must return 401 without calling upstream");

        handler.Reset();
        var expectedUpstreamAuth = WebDavProxyService.BuildBasicAuthHeader("real-user", "real-pass");
        handler.Respond = req =>
        {
            Assert(req.Headers.Authorization?.ToString() == expectedUpstreamAuth, "Upstream auth must replace proxy auth");
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            resp.Headers.Add("WWW-Authenticate", "Basic realm=\"UpstreamSecret\"");
            return resp;
        };
        (ctx, _) = CreateContext("GET", "/WebDavProxy/managed/danmaku.json");
        ctx.Request.Headers.Authorization = WebDavProxyService.BuildBasicAuthHeader("front", "secret");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 200, "Valid proxy auth should succeed");
        Assert(!ctx.Response.Headers.ContainsKey("WWW-Authenticate"), "Upstream WWW-Authenticate must be stripped in managed mode");

        // Open managed route (empty proxy creds): overrides any client Authorization
        handler.Reset();
        handler.Respond = req =>
        {
            Assert(req.Headers.Authorization?.ToString() == expectedUpstreamAuth, "Upstream auth must override client auth");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        };
        (ctx, _) = CreateContext("GET", "/WebDavProxy/managed-open/cfg.json");
        ctx.Request.Headers.Authorization = WebDavProxyService.BuildBasicAuthHeader("dummy", "dummy");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 200, "Open managed route should succeed");
    }

    // 4. Full WebDAV methods + 405 for unsupported
    {
        var methods = new[]
        {
            "GET", "HEAD", "OPTIONS", "PUT", "DELETE", "MKCOL",
            "PROPFIND", "PROPPATCH", "MOVE", "COPY", "LOCK", "UNLOCK", "REPORT", "PATCH"
        };
        foreach (var m in methods)
        {
            handler.Reset();
            handler.Respond = req =>
            {
                Assert(string.Equals(req.Method.Method, m, StringComparison.OrdinalIgnoreCase), $"Expected method {m}");
                return new HttpResponseMessage(HttpStatusCode.OK);
            };
            var (ctx, _) = CreateContext(m, "/WebDavProxy/pass/file.json");
            if (m is "MOVE" or "COPY")
            {
                ctx.Request.Headers["Destination"] = "/WebDavProxy/pass/dest.json";
            }
            await service.HandleAsync(ctx, config);
            Assert(ctx.Response.StatusCode == 200, $"Method {m} should succeed");
        }

        handler.Reset();
        var (badCtx, _) = CreateContext("TRACE", "/WebDavProxy/pass/file.json");
        await service.HandleAsync(badCtx, config);
        Assert(badCtx.Response.StatusCode == 405 && handler.Calls == 0, "Unsupported method should return 405");
        Assert(badCtx.Response.Headers.Allow.ToString().Contains("PROPFIND"), "Allow header should list WebDAV methods");
    }

    // 5. Destination header rewriting (with PathBase) and rejection
    {
        handler.Reset();
        handler.Respond = req =>
        {
            var dest = req.Headers.GetValues("Destination").Single();
            Assert(dest == "https://dav.example.com/dav/renamed.json", "Unexpected rewritten Destination: " + dest);
            return new HttpResponseMessage(HttpStatusCode.Created);
        };
        var (ctx, _) = CreateContext("MOVE", "/WebDavProxy/pass/old.json", pathBase: "/jellyfin");
        ctx.Request.Headers["Destination"] = "https://jf.example.com/jellyfin/WebDavProxy/pass/renamed.json";
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 201, "MOVE with valid PathBase Destination should succeed");

        handler.Reset();
        (ctx, _) = CreateContext("COPY", "/WebDavProxy/pass/old.json", pathBase: "/jellyfin");
        ctx.Request.Headers["Destination"] = "https://evil.example.com/jellyfin/WebDavProxy/pass/renamed.json";
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 400 && handler.Calls == 0, "External Destination must be rejected");

        handler.Reset();
        (ctx, _) = CreateContext("MOVE", "/WebDavProxy/pass/old.json", pathBase: "/jellyfin");
        ctx.Request.Headers["Destination"] = "/jellyfin/WebDavProxy/managed/renamed.json";
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 400 && handler.Calls == 0, "Cross-route Destination must be rejected");
    }

    // 6. Same-origin redirects (GET followed, external 502, loop >5 502, PUT/PROPFIND rewritten)
    {
        handler.Reset();
        handler.Respond = req =>
        {
            if (req.RequestUri!.AbsolutePath == "/dav/old.json")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("/dav/new.json", UriKind.Relative);
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"followed\":true}") };
        };
        var (ctx, respBody) = CreateContext("GET", "/WebDavProxy/pass/old.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 200 && handler.Calls == 2, "GET same-origin 302 should follow");
        Assert(Encoding.UTF8.GetString(respBody.ToArray()) == "{\"followed\":true}", "Followed response body mismatch");

        // External redirect blocked
        handler.Reset();
        handler.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://other.example.com/dav/x.json");
            return r;
        };
        (ctx, _) = CreateContext("GET", "/WebDavProxy/pass/ext.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 502, "External redirect must return 502");

        // Redirect loop > 5
        handler.Reset();
        handler.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("/dav/loop.json", UriKind.Relative);
            return r;
        };
        (ctx, _) = CreateContext("GET", "/WebDavProxy/pass/loop.json");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 502 && handler.Calls == 6, "Redirect loop >5 must return 502 after 6 calls");

        // PUT / PROPFIND redirect rewritten with PathBase
        handler.Reset();
        handler.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            r.Headers.Location = new Uri("https://dav.example.com/dav/folder/");
            return r;
        };
        (ctx, _) = CreateContext("PUT", "/WebDavProxy/pass/folder", pathBase: "/jellyfin");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 307, "PUT should return 307");
        Assert(ctx.Response.Headers.Location == "/jellyfin/WebDavProxy/pass/folder/", "PUT Location should be rewritten with PathBase");

        handler.Reset();
        handler.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("/dav/dir/?depth=1", UriKind.Relative);
            return r;
        };
        (ctx, _) = CreateContext("PROPFIND", "/WebDavProxy/pass/dir", pathBase: "/jf");
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 302, "PROPFIND should return 302");
        Assert(ctx.Response.Headers.Location == "/jf/WebDavProxy/pass/dir/?depth=1", "PROPFIND Location should be rewritten");
    }

    // 7. PROPFIND 207 XML <D:href> rewriting + malformed XML fallback
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:">
              <D:response><D:href>/dav/</D:href></D:response>
              <D:response><D:href>/dav/sub/item%201.json</D:href></D:response>
              <D:response><D:href>https://dav.example.com/dav/dir/</D:href></D:response>
              <D:response><D:href>https://other.example.com/dav/skip.json</D:href></D:response>
            </D:multistatus>
            """;

        handler.Reset();
        handler.Respond = req =>
        {
            Assert(!req.Headers.Contains("Accept-Encoding"), "PROPFIND rewrite must omit Accept-Encoding");
            return new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            };
        };
        var (ctx, respBody) = CreateContext("PROPFIND", "/WebDavProxy/pass/", pathBase: "/jf");
        ctx.Request.Headers.AcceptEncoding = "gzip, br";
        await service.HandleAsync(ctx, config);
        var outXml = Encoding.UTF8.GetString(respBody.ToArray());
        Assert(ctx.Response.StatusCode == 207, "Expected 207 Multi-Status");
        Assert(outXml.Contains("<D:href>/jf/WebDavProxy/pass/</D:href>"), "Root href rewrite failed: " + outXml);
        Assert(outXml.Contains("<D:href>/jf/WebDavProxy/pass/sub/item%201.json</D:href>"), "Relative encoded href rewrite failed: " + outXml);
        Assert(outXml.Contains("<D:href>/jf/WebDavProxy/pass/dir/</D:href>"), "Absolute same-origin href rewrite failed: " + outXml);
        Assert(outXml.Contains("<D:href>https://other.example.com/dav/skip.json</D:href>"), "Foreign href must remain untouched");

        // Malformed XML fallback
        const string broken = "<D:multistatus><broken>";
        handler.Reset();
        handler.Respond = _ => new HttpResponseMessage((HttpStatusCode)207)
        {
            Content = new StringContent(broken, Encoding.UTF8, "text/xml")
        };
        (ctx, respBody) = CreateContext("PROPFIND", "/WebDavProxy/pass/");
        await service.HandleAsync(ctx, config);
        Assert(Encoding.UTF8.GetString(respBody.ToArray()) == broken, "Malformed XML should fall back to raw bytes");
    }

    // 8. Admin controller test endpoint
    {
        var controller = new WebDavProxyAdminController(service);

        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
        var invalid = await controller.Test(new("ftp://dav.example.com/"), default);
        Assert(!invalid.Success && invalid.Message.Contains("Invalid"), "Invalid scheme should fail");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
        var invalidZh = await controller.Test(new("ftp://dav.example.com/"), default);
        Assert(!invalidZh.Success && invalidZh.Message.Contains("无效"), "Invalid scheme should fail (zh-CN)");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");

        handler.Reset();
        handler.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK);
            r.Headers.Add("DAV", "1, 2");
            r.Content.Headers.Allow.Add("OPTIONS");
            r.Content.Headers.Allow.Add("PROPFIND");
            return r;
        };
        var ok = await controller.Test(new("https://dav.example.com/dav/", true, "u", "p", 10), default);
        Assert(ok.Success && ok.Message.Contains("DAV: 1, 2") && ok.Message.Contains("PROPFIND"), "Valid test should report DAV & Allow: " + ok.Message);

        handler.Reset();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var unauth = await controller.Test(new("https://dav.example.com/dav/"), default);
        Assert(!unauth.Success && unauth.Message.Contains("401"), "401 should fail with message");

        handler.Reset();
        handler.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://evil.example.com/dav/");
            return r;
        };
        var extRedir = await controller.Test(new("https://dav.example.com/dav/"), default);
        Assert(!extRedir.Success && extRedir.Message.Contains("cross-origin"), "External redirect should fail");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
        var extRedirZh = await controller.Test(new("https://dav.example.com/dav/"), default);
        Assert(!extRedirZh.Success && extRedirZh.Message.Contains("跨域"), "External redirect should fail (zh-CN)");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
    }

    // 9. Request body size limit feature disabled only for valid proxied requests
    {
        handler.Reset();
        var (ctx, _) = CreateContext("PUT", "/WebDavProxy/pass/upload.bin");
        var limitFeature = new TestMaxRequestBodySizeFeature { MaxRequestBodySize = 1024 * 1024 };
        ctx.Features.Set<IHttpMaxRequestBodySizeFeature>(limitFeature);
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 200 && limitFeature.MaxRequestBodySize is null,
            "Valid proxied request should disable MaxRequestBodySize limit");

        handler.Reset();
        (ctx, _) = CreateContext("PUT", "/WebDavProxy/managed/upload.bin");
        limitFeature = new TestMaxRequestBodySizeFeature { MaxRequestBodySize = 1024 * 1024 };
        ctx.Features.Set<IHttpMaxRequestBodySizeFeature>(limitFeature);
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 401 && limitFeature.MaxRequestBodySize == 1024 * 1024,
            "Unauthorized request must leave MaxRequestBodySize unchanged");

        handler.Reset();
        (ctx, _) = CreateContext("PUT", "/WebDavProxy/unknown/upload.bin");
        limitFeature = new TestMaxRequestBodySizeFeature { MaxRequestBodySize = 1024 * 1024 };
        ctx.Features.Set<IHttpMaxRequestBodySizeFeature>(limitFeature);
        await service.HandleAsync(ctx, config);
        Assert(ctx.Response.StatusCode == 404 && limitFeature.MaxRequestBodySize == 1024 * 1024,
            "Unknown route request must leave MaxRequestBodySize unchanged");
    }
}

static async Task RunLoopbackIntegrationTestAsync()
{
    var storage = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    var expectedAuth = WebDavProxyService.BuildBasicAuthHeader("up-user", "up-pass");

    var upstreamBuilder = WebApplication.CreateSlimBuilder();
    upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    upstreamBuilder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);
    await using var upstreamApp = upstreamBuilder.Build();
    upstreamApp.Run(async ctx =>
    {
        if (ctx.Request.Headers.Authorization != expectedAuth)
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"Loopback\"";
            return;
        }

        var path = ctx.Request.Path.Value ?? "/";
        if (ctx.Request.Method == "GET" && path == "/dav/redirect.json")
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = "/dav/data.json";
            return;
        }

        if (ctx.Request.Method == "PUT")
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            storage[path] = ms.ToArray();
            ctx.Response.StatusCode = 201;
            return;
        }

        if (ctx.Request.Method == "GET")
        {
            if (storage.TryGetValue(path, out var bytes))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.Body.WriteAsync(bytes);
                return;
            }
            ctx.Response.StatusCode = 404;
            return;
        }

        if (ctx.Request.Method == "MOVE")
        {
            var dest = ctx.Request.Headers["Destination"].ToString();
            var destPath = new Uri(dest).AbsolutePath;
            if (storage.Remove(path, out var data))
            {
                storage[destPath] = data;
                ctx.Response.StatusCode = 201;
                return;
            }
            ctx.Response.StatusCode = 404;
            return;
        }

        if (ctx.Request.Method == "PROPFIND")
        {
            ctx.Response.StatusCode = 207;
            ctx.Response.ContentType = "application/xml; charset=utf-8";
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\">");
            foreach (var key in storage.Keys)
            {
                sb.Append("<D:response><D:href>").Append(key).Append("</D:href></D:response>");
            }
            sb.Append("</D:multistatus>");
            await ctx.Response.WriteAsync(sb.ToString());
            return;
        }

        ctx.Response.StatusCode = 200;
    });
    await upstreamApp.StartAsync();
    var upstreamAddress = upstreamApp.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    using var proxyService = new WebDavProxyService();
    var proxyConfig = new Configuration
    {
        Enabled = true,
        TimeoutSeconds = 10,
        Routes =
        [
            new ProxyRoute
            {
                Name = "danmaku",
                Enabled = true,
                UpstreamUrl = $"{upstreamAddress}/dav/",
                ManagedCredentials = true,
                ProxyUsername = "puser",
                ProxyPassword = "ppass",
                UpstreamUsername = "up-user",
                UpstreamPassword = "up-pass",
                RewritePropfindHref = true
            }
        ]
    };

    var proxyBuilder = WebApplication.CreateSlimBuilder();
    proxyBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    proxyBuilder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1024 * 1024);
    await using var proxyApp = proxyBuilder.Build();
    proxyApp.Use(async (ctx, next) =>
    {
        if (WebDavProxyService.MatchesPrefix(ctx.Request.Path))
        {
            await proxyService.HandleAsync(ctx, proxyConfig);
            return;
        }
        await next(ctx);
    });
    await proxyApp.StartAsync();
    var proxyAddress = proxyApp.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    using var client = new HttpClient { BaseAddress = new Uri(proxyAddress) };
    var proxyAuth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("puser:ppass")));

    // PUT without auth -> 401
    using (var unauthPut = new HttpRequestMessage(HttpMethod.Put, "/WebDavProxy/danmaku/temp.json")
    {
        Content = new StringContent("{\"d\":1}", Encoding.UTF8, "application/json")
    })
    {
        using var r = await client.SendAsync(unauthPut);
        Assert(r.StatusCode == HttpStatusCode.Unauthorized, "Loopback unauth PUT should return 401");
    }

    // PUT with Method C proxy auth
    using (var put = new HttpRequestMessage(HttpMethod.Put, "/WebDavProxy/danmaku/temp.json")
    {
        Content = new StringContent("{\"d\":1}", Encoding.UTF8, "application/json")
    })
    {
        put.Headers.Authorization = proxyAuth;
        using var r = await client.SendAsync(put);
        Assert(r.StatusCode == HttpStatusCode.Created, "Loopback PUT should return 201");
    }

    // MOVE temp.json -> data.json
    using (var move = new HttpRequestMessage(new HttpMethod("MOVE"), "/WebDavProxy/danmaku/temp.json"))
    {
        move.Headers.Authorization = proxyAuth;
        move.Headers.TryAddWithoutValidation("Destination", $"{proxyAddress}/WebDavProxy/danmaku/data.json");
        using var r = await client.SendAsync(move);
        Assert(r.StatusCode == HttpStatusCode.Created, "Loopback MOVE should return 201");
    }

    // GET via same-origin 302 redirect
    using (var get = new HttpRequestMessage(HttpMethod.Get, "/WebDavProxy/danmaku/redirect.json"))
    {
        get.Headers.Authorization = proxyAuth;
        using var r = await client.SendAsync(get);
        var body = await r.Content.ReadAsStringAsync();
        Assert(r.StatusCode == HttpStatusCode.OK && body == "{\"d\":1}", "Loopback GET 302 should return moved payload");
    }

    // PROPFIND with <D:href> rewriting
    using (var propfind = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/WebDavProxy/danmaku/"))
    {
        propfind.Headers.Authorization = proxyAuth;
        using var r = await client.SendAsync(propfind);
        var xml = await r.Content.ReadAsStringAsync();
        Assert((int)r.StatusCode == 207 && xml.Contains("<D:href>/WebDavProxy/danmaku/data.json</D:href>"),
            "Loopback PROPFIND should rewrite href: " + xml);
    }

    // PUT & GET 2 MiB payload through proxy despite Kestrel's 1 MiB server limit
    {
        var largePayload = new byte[2 * 1024 * 1024];
        new Random(42).NextBytes(largePayload);

        using (var put = new HttpRequestMessage(HttpMethod.Put, "/WebDavProxy/danmaku/large.bin")
        {
            Content = new ByteArrayContent(largePayload)
        })
        {
            put.Headers.Authorization = proxyAuth;
            using var r = await client.SendAsync(put);
            Assert(r.StatusCode == HttpStatusCode.Created,
                $"Loopback 2 MiB PUT should return 201, got {(int)r.StatusCode}");
        }

        using (var get = new HttpRequestMessage(HttpMethod.Get, "/WebDavProxy/danmaku/large.bin"))
        {
            get.Headers.Authorization = proxyAuth;
            using var r = await client.SendAsync(get);
            var received = await r.Content.ReadAsByteArrayAsync();
            Assert(r.StatusCode == HttpStatusCode.OK && received.Length == largePayload.Length && received.AsSpan().SequenceEqual(largePayload),
                "Loopback 2 MiB GET payload mismatch");
        }
    }
}

await RunUnitTestsAsync();
await RunLoopbackIntegrationTestAsync();
Console.WriteLine("webdav-proxy tests passed");

sealed class StubHandler : HttpMessageHandler
{
    public int Calls { get; private set; }
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new(HttpStatusCode.OK);

    public void Reset()
    {
        Calls = 0;
        Respond = _ => new(HttpStatusCode.OK);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Respond(request));
    }
}

sealed class TestMaxRequestBodySizeFeature : IHttpMaxRequestBodySizeFeature
{
    public bool IsReadOnly { get; init; }
    public long? MaxRequestBodySize { get; set; }
}
