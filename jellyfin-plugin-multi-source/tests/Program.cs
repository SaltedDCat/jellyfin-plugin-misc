using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.MultiSource;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

var failures = 0;

void Assert(bool condition, string message)
{
    if (!condition)
    {
        Console.Error.WriteLine($"FAIL: {message}");
        failures++;
    }
}

void AssertEqual<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        Console.Error.WriteLine($"FAIL: {message} (expected={expected}, actual={actual})");
        failures++;
    }
}

// 1. Extension parsing
{
    var exts = NstrmParser.ParseExtensions("nstrm, .XSTRM ; .alt ");
    AssertEqual(3, exts.Count, "ParseExtensions count");
    AssertEqual(".nstrm", exts[0], "ParseExtensions[0]");
    AssertEqual(".xstrm", exts[1], "ParseExtensions[1]");
    AssertEqual(".alt", exts[2], "ParseExtensions[2]");
    AssertEqual(".nstrm", NstrmParser.ParseExtensions("")[0], "ParseExtensions default");
}

// 2. Content parsing (plain URL, comments, BOM, JSON, protocol detection)
{
    var plain = NstrmParser.ParseContent("\uFEFF# comment\n  https://example.com/115/video.mkv  \n");
    Assert(plain is not null, "Plain URL parsed");
    AssertEqual("https://example.com/115/video.mkv", plain!.Url, "Plain URL value");
    AssertEqual(MediaProtocol.Http, plain.Protocol, "Plain URL protocol");
    Assert(plain.IsRemote, "Plain URL is remote");

    var local = NstrmParser.ParseContent("/mnt/nas/movie.mkv");
    Assert(local is not null, "Local path parsed");
    AssertEqual(MediaProtocol.File, local!.Protocol, "Local protocol");
    Assert(!local.IsRemote, "Local is not remote");

    var json = NstrmParser.ParseContent("""
    {
      "url": "https://cdn.example.com/stream.mkv",
      "name": "115直连",
      "key": "115-vip",
      "priority": 5,
      "headers": {
        "User-Agent": "TestAgent/1.0",
        "Referer": "https://115.com/"
      }
    }
    """);
    Assert(json is not null, "JSON parsed");
    AssertEqual("https://cdn.example.com/stream.mkv", json!.Url, "JSON URL");
    AssertEqual("115直连", json.DisplayNameOverride, "JSON name");
    AssertEqual("115-vip", json.KeyOverride, "JSON key");
    AssertEqual(5, json.PriorityOverride, "JSON priority");
    AssertEqual("TestAgent/1.0", json.Headers["User-Agent"], "JSON header UA");
    AssertEqual("https://115.com/", json.Headers["Referer"], "JSON header Referer");
}

// 3. Deterministic UUIDv5
{
    var versionId = Guid.NewGuid();
    var id1 = NstrmParser.CreateDeterministicGuid(versionId, "115", "Show.115.nstrm");
    var id2 = NstrmParser.CreateDeterministicGuid(versionId, "115", "Show.115.nstrm");
    var id3 = NstrmParser.CreateDeterministicGuid(versionId, "123", "Show.123.nstrm");
    AssertEqual(32, id1.Length, "UUIDv5 length is 32 hex chars");
    Assert(Guid.TryParseExact(id1, "N", out _), "UUIDv5 is valid N-format Guid");
    AssertEqual(id1, id2, "UUIDv5 is deterministic");
    Assert(id1 != id3, "UUIDv5 differs by source");
}

// 4. Multi-version longest-stem matching & boundary checks
{
    var config = new Configuration();
    var v1080 = new VideoFileDescriptor(Guid.NewGuid(), "/media/Movie - 1080p.mkv", "Movie - 1080p");
    var v4k = new VideoFileDescriptor(Guid.NewGuid(), "/media/Movie - 4K.mkv", "Movie - 4K");
    var ep1 = new VideoFileDescriptor(Guid.NewGuid(), "/media/Episode 1.mkv", "Episode 1");
    var ep10 = new VideoFileDescriptor(Guid.NewGuid(), "/media/Episode 10.mkv", "Episode 10");
    var strmPrimary = new VideoFileDescriptor(Guid.NewGuid(), "/media/Show S01E01.115.strm", "Show S01E01.115");

    var mirrorFiles = new[]
    {
        "/media/Movie - 1080p.115.nstrm",
        "/media/Movie - 1080p.mkv.123.nstrm",
        "/media/Movie - 4K.strm115.nstrm",
        "/media/Episode 10.115.nstrm",
        "/media/Show S01E01.123.nstrm"
    };

    var matches = NstrmParser.MatchDirectoryMirrors(
        [v1080, v4k, ep1, ep10, strmPrimary],
        mirrorFiles,
        [".nstrm"],
        config,
        p => NstrmParser.ParseContent($"https://example.com/{Uri.EscapeDataString(Path.GetFileName(p))}"));

    AssertEqual(5, matches.Count, "All 5 mirror files matched");

    var m1080 = matches.Where(m => m.OwnerVersionId == v1080.Id).OrderBy(m => m.Priority).ToList();
    AssertEqual(2, m1080.Count, "1080p has 2 mirrors");
    AssertEqual("115", m1080[0].SourceKey, "1080p mirror 0 key");
    AssertEqual("115网盘", m1080[0].DisplayName, "1080p mirror 0 display name");
    AssertEqual("123", m1080[1].SourceKey, "1080p mirror 1 key (.mkv.123.nstrm)");
    AssertEqual("123网盘", m1080[1].DisplayName, "1080p mirror 1 display name");

    var m4k = matches.Where(m => m.OwnerVersionId == v4k.Id).ToList();
    AssertEqual(1, m4k.Count, "4K has 1 mirror");
    AssertEqual("115", m4k[0].SourceKey, "4K strm115 normalized to 115");
    AssertEqual("115网盘", m4k[0].DisplayName, "4K display name");

    AssertEqual(0, matches.Count(m => m.OwnerVersionId == ep1.Id), "Episode 1 did NOT match Episode 10.115.nstrm");
    AssertEqual(1, matches.Count(m => m.OwnerVersionId == ep10.Id), "Episode 10 matched Episode 10.115.nstrm");

    var mStrm = matches.Where(m => m.OwnerVersionId == strmPrimary.Id).ToList();
    AssertEqual(1, mStrm.Count, "Primary .115.strm matched sibling .123.nstrm");
    AssertEqual("123", mStrm[0].SourceKey, "Sibling .123.nstrm key");
}

// 5. CloneMediaSource preserves MediaStreams & external subtitles, clears DeliveryUrl, disables probing
{
    var config = new Configuration { AllowProbeWhenPrimaryEmpty = false };
    var baseSource = new MediaSourceInfo
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "Movie - 4K",
        Path = "/media/Movie - 4K.mkv",
        Container = "mkv",
        Size = 10_000_000_000,
        RunTimeTicks = TimeSpan.FromMinutes(120).Ticks,
        Bitrate = 25_000_000,
        Protocol = MediaProtocol.File,
        IsRemote = false,
        HasSegments = true,
        MediaStreams =
        [
            new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 },
            new MediaStream
            {
                Index = 1,
                Type = MediaStreamType.Subtitle,
                Codec = "ass",
                Language = "chi",
                IsExternal = true,
                Path = "/media/Movie - 4K.chi.ass",
                DeliveryMethod = SubtitleDeliveryMethod.External,
                DeliveryUrl = "/Videos/old/old/Subtitles/1/Stream.ass"
            }
        ]
    };

    var mirror = new MirrorSourceEntry
    {
        SourceId = NstrmParser.CreateDeterministicGuid(Guid.Parse(baseSource.Id), "115", "Movie - 4K.115.nstrm"),
        OwnerVersionId = Guid.Parse(baseSource.Id),
        SourceKey = "115",
        DisplayName = "115网盘",
        TargetUrl = "https://115.example.com/movie-4k.mkv",
        Protocol = MediaProtocol.Http,
        IsRemote = true,
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["User-Agent"] = "UA/1.0" }
    };

    var cloned = NstrmMediaSourceProvider.CloneMediaSource(baseSource, mirror, config);
    AssertEqual(mirror.SourceId, cloned.Id, "Cloned Id");
    AssertEqual("Movie - 4K · 115网盘", cloned.Name, "Cloned Name");
    AssertEqual(mirror.TargetUrl, cloned.Path, "Cloned Path");
    AssertEqual(MediaProtocol.Http, cloned.Protocol, "Cloned Protocol");
    Assert(cloned.IsRemote, "Cloned IsRemote");
    Assert(!cloned.SupportsProbing, "Cloned SupportsProbing disabled");
    Assert(cloned.HasSegments, "Cloned HasSegments preserved");
    AssertEqual(2, cloned.MediaStreams.Count, "Cloned MediaStreams count");
    AssertEqual("/media/Movie - 4K.chi.ass", cloned.MediaStreams[1].Path, "External subtitle path preserved");
    Assert(cloned.MediaStreams[1].IsExternal, "External subtitle flag preserved");
    Assert(cloned.MediaStreams[1].DeliveryUrl is null, "DeliveryUrl cleared");
    Assert(cloned.MediaStreams[1].DeliveryMethod is null, "DeliveryMethod cleared");
    Assert(baseSource.MediaStreams[1].DeliveryUrl is not null, "Original baseSource DeliveryUrl untouched");
    AssertEqual("UA/1.0", cloned.RequiredHttpHeaders["User-Agent"], "Headers copied");
}

// 6. DefaultSourceMode LAN vs WAN IP detection & resolution
{
    Assert(NstrmParser.IsPrivateOrLocalIp(IPAddress.Loopback), "127.0.0.1 is local");
    Assert(NstrmParser.IsPrivateOrLocalIp(IPAddress.Parse("192.168.1.50")), "192.168.x.x is LAN");
    Assert(NstrmParser.IsPrivateOrLocalIp(IPAddress.Parse("10.0.0.8")), "10.x.x.x is LAN");
    Assert(NstrmParser.IsPrivateOrLocalIp(IPAddress.Parse("172.16.5.1")), "172.16.x.x is LAN");
    Assert(NstrmParser.IsPrivateOrLocalIp(IPAddress.Parse("::ffff:192.168.0.1")), "IPv4-mapped LAN");
    Assert(!NstrmParser.IsPrivateOrLocalIp(IPAddress.Parse("8.8.8.8")), "8.8.8.8 is WAN");

    var mirrors = new List<MirrorSourceEntry>
    {
        new() { SourceId = "aaa", SourceKey = "115", DisplayName = "115网盘", Priority = 5 }
    };
    var primaryOnly = new Configuration { DefaultMode = DefaultSourceMode.PrimaryOnly };
    var priorityOrder = new Configuration { DefaultMode = DefaultSourceMode.PriorityOrder };
    var lanWan = new Configuration { DefaultMode = DefaultSourceMode.LanPrimaryWanPriority };

    Assert(NstrmIndexService.ResolveDefaultMirror(mirrors, 10, IPAddress.Parse("8.8.8.8"), primaryOnly) is null, "PrimaryOnly always picks primary");
    AssertEqual("aaa", NstrmIndexService.ResolveDefaultMirror(mirrors, 10, IPAddress.Parse("192.168.1.2"), priorityOrder)?.SourceId, "PriorityOrder picks higher-priority mirror");
    Assert(NstrmIndexService.ResolveDefaultMirror(mirrors, 10, IPAddress.Parse("192.168.1.2"), lanWan) is null, "LanPrimaryWanPriority picks primary on LAN");
    AssertEqual("aaa", NstrmIndexService.ResolveDefaultMirror(mirrors, 10, IPAddress.Parse("8.8.8.8"), lanWan)?.SourceId, "LanPrimaryWanPriority picks mirror on WAN");
}

// 7. Middleware helpers (script path, HTML injection, virtual item rewrite, PlaybackInfo rewrite, web asset override)
{
    Assert(MultiSourceMiddleware.IsScriptPath("/web/multi-source-web.js"), "Script path /web/multi-source-web.js");
    Assert(MultiSourceMiddleware.IsScriptPath("/jellyfin/MultiSource/web.js"), "Script path with baseUrl");
    Assert(!MultiSourceMiddleware.IsScriptPath("/web/assets/plugins/multi-source-web.js"), "Static asset path must not be intercepted");
    Assert(!MultiSourceMiddleware.IsScriptPath("/jellyfin/web/assets/plugins/multi-source-web.js"), "Static asset path with baseUrl must not be intercepted");

    var html = "<html><head><title>Jellyfin</title></head><body></body></html>";
    var injected = MultiSourceMiddleware.InjectScriptTag(html, "0.1.0.0");
    Assert(injected.Contains("<script defer src=\"multi-source-web.js?v=0.1.0.0\"></script></head>", StringComparison.Ordinal), "HTML script injected before </head>");
    AssertEqual(injected, MultiSourceMiddleware.InjectScriptTag(injected, "0.1.0.0"), "HTML script not double-injected");

    var injectedOverride = MultiSourceMiddleware.InjectScriptTag(html, "0.1.0.3", "/web/assets/plugins/multi-source-web.js");
    Assert(injectedOverride.Contains("<script defer src=\"/web/assets/plugins/multi-source-web.js\"></script></head>", StringComparison.Ordinal), "HTML override URL injected");

    AssertEqual(new Version(0, 1, 0, 3), MultiSourceMiddleware.ParseScriptVersion("/*! @multi-source-web-version: 0.1.0.3 */\n(() => {})();"), "ParseScriptVersion header");
    AssertEqual(new Version(0, 1, 0, 4), MultiSourceMiddleware.ParseScriptVersion("(()=>{window.__saltedDCatMultiSourceWebVersion=\"0.1.0.4\"})()"), "ParseScriptVersion minified global");
    Assert(MultiSourceMiddleware.ParseScriptVersion("console.log('no version')") is null, "ParseScriptVersion missing header");
    Assert(MultiSourceMiddleware.CompareVersions(new Version(0, 1, 0, 3), new Version(0, 1, 0)) > 0, "CompareVersions newer revision");
    Assert(MultiSourceMiddleware.CompareVersions(new Version(0, 1, 0, 0), new Version(0, 1, 0)) == 0, "CompareVersions normalized zero revision");
    Assert(MultiSourceMiddleware.CompareVersions(new Version(0, 1, 0, 2), new Version(0, 1, 0, 3)) < 0, "CompareVersions older revision");

    Assert(MultiSourceMiddleware.IsExternalScriptUrl("/web/assets/plugins/multi-source-web.js"), "Leading slash URL detected");
    Assert(MultiSourceMiddleware.IsExternalScriptUrl("https://cdn.example.com/ms.js"), "HTTPS URL detected");
    Assert(!MultiSourceMiddleware.IsExternalScriptUrl("assets/plugins/multi-source-web.js"), "Relative path not external URL");

    var tempWebDir = Path.Combine(Path.GetTempPath(), $"ms-web-test-{Guid.NewGuid():N}");
    try
    {
        var pluginAssetDir = Path.Combine(tempWebDir, "assets", "plugins");
        Directory.CreateDirectory(pluginAssetDir);
        var webAssetPath = Path.Combine(pluginAssetDir, "multi-source-web.js");
        var customOverridePath = Path.Combine(tempWebDir, "custom-override.js");
        var embedded = Encoding.UTF8.GetBytes("/*! @multi-source-web-version: 0.1.0.3 */\n//embedded");
        File.WriteAllText(customOverridePath, "/*! @multi-source-web-version: 9.9.9.9 */\n//override");

        // Auto with newer web asset
        File.WriteAllText(webAssetPath, "/*! @multi-source-web-version: 0.1.0.4 */\n//web-newer");
        var rNewer = MultiSourceMiddleware.ResolveWebScript(tempWebDir, new Configuration { WebAssetMode = WebAssetMode.Auto }, embedded, "0.1.0.3");
        AssertEqual("web", rNewer.SourceKind, "Auto picks newer web asset");
        Assert(Encoding.UTF8.GetString(rNewer.Bytes).Contains("web-newer", StringComparison.Ordinal), "Auto newer web bytes");

        // Auto with same web asset -> embedded
        File.WriteAllText(webAssetPath, "/*! @multi-source-web-version: 0.1.0.3 */\n//web-same");
        var rSame = MultiSourceMiddleware.ResolveWebScript(tempWebDir, new Configuration { WebAssetMode = WebAssetMode.Auto }, embedded, "0.1.0.3");
        AssertEqual("embedded", rSame.SourceKind, "Auto keeps embedded when web version is equal");

        // Auto with older web asset -> embedded
        File.WriteAllText(webAssetPath, "/*! @multi-source-web-version: 0.1.0.2 */\n//web-older");
        var rOlder = MultiSourceMiddleware.ResolveWebScript(tempWebDir, new Configuration { WebAssetMode = WebAssetMode.Auto }, embedded, "0.1.0.3");
        AssertEqual("embedded", rOlder.SourceKind, "Auto keeps embedded when web version is older");

        // PreferWeb picks older web asset
        var rPrefer = MultiSourceMiddleware.ResolveWebScript(tempWebDir, new Configuration { WebAssetMode = WebAssetMode.PreferWeb }, embedded, "0.1.0.3");
        AssertEqual("web", rPrefer.SourceKind, "PreferWeb picks web asset even when older");

        // EmbeddedOnly ignores newer web asset
        File.WriteAllText(webAssetPath, "/*! @multi-source-web-version: 0.2.0.0 */\n//web-much-newer");
        var rEmbOnly = MultiSourceMiddleware.ResolveWebScript(tempWebDir, new Configuration { WebAssetMode = WebAssetMode.EmbeddedOnly }, embedded, "0.1.0.3");
        AssertEqual("embedded", rEmbOnly.SourceKind, "EmbeddedOnly ignores web asset");

        // Explicit local file override wins even when EmbeddedOnly
        var rOverride = MultiSourceMiddleware.ResolveWebScript(tempWebDir, new Configuration { WebAssetMode = WebAssetMode.EmbeddedOnly, WebAssetOverridePath = customOverridePath }, embedded, "0.1.0.3");
        AssertEqual("override", rOverride.SourceKind, "Local file override takes precedence");
        Assert(Encoding.UTF8.GetString(rOverride.Bytes).Contains("override", StringComparison.Ordinal), "Override file bytes returned");
    }
    finally
    {
        if (Directory.Exists(tempWebDir))
        {
            Directory.Delete(tempWebDir, recursive: true);
        }
    }
}

// SQLite round trip with no library implementation: any playback query would fail.
{
    var root = Directory.CreateTempSubdirectory("multi-source-").FullName;
    try
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "season")).FullName;
        var first = new VideoFileDescriptor(Guid.NewGuid(), Path.Combine(dir, "E01.mkv"), "E01");
        var second = new VideoFileDescriptor(Guid.NewGuid(), Path.Combine(dir, "E02.mkv"), "E02");
        File.WriteAllText(first.Path, "");
        File.WriteAllText(second.Path, "");
        var inventory = new Dictionary<string, List<VideoFileDescriptor>> { [dir] = [first, second] };
        var file = Path.Combine(dir, "E01.115.nstrm");
        File.WriteAllText(file, "https://example.com/video");
        NstrmIndexService OpenIndex() => new(null!, root, null!, NullLogger<NstrmIndexService>.Instance);
        var index = OpenIndex();
        Assert(index.Load(), "fresh database requires bootstrap");
        var store = new NstrmIndexStore(root);
        store.Save(new(), DateTime.UtcNow, default);
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?>
        {
            [first.Id] = first, [second.Id] = second
        }, default);
        var row = store.Load().Directories[dir];
        AssertEqual(2, row.Videos.Count, "persist video without mirrors");
        AssertEqual(1, row.Mirrors.Count, "persist matched mirror");
        var sourceId = row.Mirrors.Single().SourceId;
        var legacyRoot = Path.Combine(root, "legacy");
        var legacyFolder = Directory.CreateDirectory(Path.Combine(legacyRoot, "multi-source"));
        File.WriteAllText(Path.Combine(legacyFolder.FullName, "index.json"),
            System.Text.Json.JsonSerializer.Serialize(new PersistedIndexState { Entries = row.Mirrors.ToList() }));
        var legacy = new NstrmIndexService(null!, legacyRoot, null!, NullLogger<NstrmIndexService>.Instance);
        Assert(legacy.Load(), "legacy cache requires bootstrap");
        Assert(legacy.TryGetMirrorBySourceId(sourceId, out _), "legacy cache serves mirrors during bootstrap");
        File.Delete(file);
        index = OpenIndex();
        Assert(!index.Load(), "restore completed inventory");
        AssertEqual(sourceId, index.ResolvePlaybackTarget(first.Id, sourceId, null, null, new())?.SourceId,
            "playback uses memory without rescanning deleted file");
        Assert(index.ResolvePlaybackTarget(second.Id, null, null, null, new()) is null, "local-only lookup");

        // Trickplay DTO augmentation & middleware rewrites for mirror sources
        {
            var ownerIdN = first.Id.ToString("N");
            var tpInfo = new TrickplayInfoDto(new Jellyfin.Database.Implementations.Entities.TrickplayInfo
            {
                ItemId = first.Id,
                Width = 320,
                Height = 180,
                TileWidth = 10,
                TileHeight = 10,
                ThumbnailCount = 100,
                Interval = 10000,
                Bandwidth = 12345
            });
            var sharedResolutions = new Dictionary<int, TrickplayInfoDto> { [320] = tpInfo };
            var origDict = new Dictionary<string, Dictionary<int, TrickplayInfoDto>> { [ownerIdN] = sharedResolutions };

            var singleDto = new BaseItemDto { Id = first.Id, Trickplay = origDict };
            MultiSourceDtoResultFilter.AugmentResultValue(singleDto, index);
            Assert(!ReferenceEquals(origDict, singleDto.Trickplay), "Trickplay dict cloned instead of mutating original");
            Assert(!origDict.ContainsKey(sourceId), "Original Trickplay dict untouched");
            Assert(singleDto.Trickplay!.TryGetValue(sourceId, out var mirrorTp) && mirrorTp.ContainsKey(320), "Single BaseItemDto Trickplay augmented for mirror");

            var queryOrigDict = new Dictionary<string, Dictionary<int, TrickplayInfoDto>> { [ownerIdN] = sharedResolutions };
            var queryItem = new BaseItemDto { Id = first.Id, Trickplay = queryOrigDict };
            var queryResult = new QueryResult<BaseItemDto>(0, 1, [queryItem]);
            MultiSourceDtoResultFilter.AugmentResultValue(queryResult, index);
            Assert(queryItem.Trickplay!.ContainsKey(sourceId), "QueryResult<BaseItemDto> Trickplay augmented for mirror");

            var listOrigDict = new Dictionary<string, Dictionary<int, TrickplayInfoDto>> { [ownerIdN] = sharedResolutions };
            var listItem = new BaseItemDto { Id = first.Id, Trickplay = listOrigDict };
            MultiSourceDtoResultFilter.AugmentResultValue(new List<BaseItemDto> { listItem }, index);
            Assert(listItem.Trickplay!.ContainsKey(sourceId), "List<BaseItemDto> Trickplay augmented for mirror");

            var tpJpgCtx = new DefaultHttpContext();
            tpJpgCtx.Request.Path = $"/Videos/{ownerIdN}/Trickplay/320/0.jpg";
            tpJpgCtx.Request.QueryString = new QueryString($"?MediaSourceId={sourceId}&api_key=abc");
            Assert(MultiSourceMiddleware.TryRewriteTrickplay(tpJpgCtx, tpJpgCtx.Request.Path.Value!, index), "Trickplay jpg query rewritten");
            AssertEqual($"/Videos/{ownerIdN}/Trickplay/320/0.jpg", tpJpgCtx.Request.Path.Value, "Trickplay jpg path kept");
            Assert(tpJpgCtx.Request.QueryString.Value!.Contains($"MediaSourceId={ownerIdN}", StringComparison.Ordinal), "Trickplay jpg MediaSourceId rewritten");
            Assert(tpJpgCtx.Request.QueryString.Value!.Contains("api_key=abc", StringComparison.Ordinal), "Trickplay jpg other query preserved");

            var tpM3u8Ctx = new DefaultHttpContext();
            tpM3u8Ctx.Request.Path = $"/jellyfin/Videos/{sourceId}/Trickplay/320/tiles.m3u8";
            tpM3u8Ctx.Request.QueryString = new QueryString($"?mediaSourceId={sourceId}");
            Assert(MultiSourceMiddleware.TryRewriteTrickplay(tpM3u8Ctx, tpM3u8Ctx.Request.Path.Value!, index), "Trickplay m3u8 route and query rewritten");
            AssertEqual($"/jellyfin/Videos/{ownerIdN}/Trickplay/320/tiles.m3u8", tpM3u8Ctx.Request.Path.Value, "Trickplay m3u8 route rewritten");
            Assert(tpM3u8Ctx.Request.QueryString.Value!.Contains($"mediaSourceId={ownerIdN}", StringComparison.Ordinal), "Trickplay m3u8 case-insensitive query rewritten");

            var tpLocalCtx = new DefaultHttpContext();
            tpLocalCtx.Request.Path = $"/Videos/{ownerIdN}/Trickplay/320/0.jpg";
            tpLocalCtx.Request.QueryString = new QueryString($"?MediaSourceId={ownerIdN}");
            Assert(!MultiSourceMiddleware.TryRewriteTrickplay(tpLocalCtx, tpLocalCtx.Request.Path.Value!, index), "Trickplay non-mirror left untouched");

            var segCtx = new DefaultHttpContext();
            segCtx.Request.Path = $"/jellyfin/MediaSegments/{sourceId}";
            Assert(MultiSourceMiddleware.TryRewriteMediaSegments(segCtx, segCtx.Request.Path.Value!, index), "MediaSegments mirror rewritten");
            AssertEqual($"/jellyfin/MediaSegments/{ownerIdN}", segCtx.Request.Path.Value, "MediaSegments path rewritten to owner");

            var isGetCtx = new DefaultHttpContext();
            isGetCtx.Request.Path = $"/Episode/{sourceId}/Segments";
            Assert(MultiSourceMiddleware.TryRewriteIntroSkipper(isGetCtx, isGetCtx.Request.Path.Value!, index), "IntroSkipper Segments rewritten");
            AssertEqual($"/Episode/{ownerIdN}/Segments", isGetCtx.Request.Path.Value, "IntroSkipper Segments path rewritten");

            var isPutCtx = new DefaultHttpContext();
            isPutCtx.Request.Path = $"/Episode/{sourceId}/Segments/01a1f055315a76e3a2ff6fbcb8d76501";
            Assert(MultiSourceMiddleware.TryRewriteIntroSkipper(isPutCtx, isPutCtx.Request.Path.Value!, index), "IntroSkipper Segments/{id} rewritten");
            AssertEqual($"/Episode/{ownerIdN}/Segments/01a1f055315a76e3a2ff6fbcb8d76501", isPutCtx.Request.Path.Value, "IntroSkipper Segments/{id} path rewritten");

            var imgCtx = new DefaultHttpContext();
            imgCtx.Request.Path = $"/Items/{sourceId}/Images/Chapter/0";
            Assert(MultiSourceMiddleware.TryRewriteVirtualItemImages(imgCtx, imgCtx.Request.Path.Value!, index), "Chapter image mirror rewritten");
            AssertEqual($"/Items/{ownerIdN}/Images/Chapter/0", imgCtx.Request.Path.Value, "Chapter image path rewritten to owner");

            var imgLocalCtx = new DefaultHttpContext();
            imgLocalCtx.Request.Path = $"/Items/{ownerIdN}/Images/Chapter/0";
            Assert(!MultiSourceMiddleware.TryRewriteVirtualItemImages(imgLocalCtx, imgLocalCtx.Request.Path.Value!, index), "Chapter image non-mirror untouched");
        }

        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?>(), default, new Progress<double>(), inventory);
        Assert(!index.TryGetMirrorBySourceId(sourceId, out _), "post-scan discovers sidecar deletion");
        File.WriteAllText(file, "https://example.com/new");
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddSeconds(-10));
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?>(), default, new Progress<double>(), inventory);
        AssertEqual("https://example.com/new", index.GetMirrorsForVersion(first.Id).Single().TargetUrl, "sidecar addition");
        File.Delete(file);
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [second.Id] = second }, default);
        Assert(!index.TryGetMirrorBySourceId(sourceId, out _), "remove stale source on sibling event");
        var moved = first with { Path = Path.Combine(root, "E01.mkv") };
        File.Move(first.Path, moved.Path);
        File.WriteAllText(Path.Combine(root, "E01.115.nstrm"), "https://example.com/moved");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [first.Id] = moved }, default);
        AssertEqual(second.Id, store.Load().Directories[dir].Videos.Single().Id, "move removes old path");
        AssertEqual("https://example.com/moved", index.GetMirrorsForVersion(first.Id).Single().TargetUrl, "move rematches");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [first.Id] = null }, default);
        index = OpenIndex();
        index.Load();
        AssertEqual(1, index.GetStatus().TrackedDirectories, "drop empty directory");
        AssertEqual(0, index.GetStatus().TotalMirrors, "deletion survives restart");
        // Both old STRMs disappear without ItemRemoved. A delayed update must not reclaim either mirror.
        File.Move(moved.Path, first.Path);
        var old = new[] { first, second }.Select(v => v with
        {
            Id = Guid.NewGuid(), Path = Path.ChangeExtension(v.Path, "strm115.strm")
        }).ToArray();
        foreach (var video in old) File.WriteAllText(video.Path, "https://example.com/115");
        await index.UpdateAsync(old.Append(first).ToDictionary(v => v.Id, v => (VideoFileDescriptor?)v), default);
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
        foreach (var video in old) File.Move(video.Path, Path.ChangeExtension(video.Path, "nstrm"));
        File.WriteAllText(Path.Combine(dir, "E99.nstrm"), "https://example.com/orphan");
        File.WriteAllText(Path.Combine(dir, "E02.empty.nstrm"), "");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [first.Id] = first }, default);
        AssertEqual(2, index.GetStatus().MissingVideos, "missing STRM candidates counted");
        AssertEqual(2, index.GetStatus().UnindexedMirrors, "orphan and empty sidecars counted");
        foreach (var video in new[] { first, second })
            AssertEqual("115", index.GetMirrorsForVersion(video.Id).Single().SourceKey, "renamed mirror follows real video");
        index = OpenIndex();
        index.Load();
        AssertEqual(2, index.GetStatus().MissingVideos, "diagnostics survive restart");
        AssertEqual(2, index.GetIssues().Count(i => i.Kind == "MissingVideo"), "missing paths persist");
        Assert(index.GetIssues().Any(i => i.Reason == "Empty file"), "empty file diagnostic");
        Assert(index.GetIssues().Any(i => i.Reason == "No matching video"), "unmatched diagnostic");
        var duplicate = first with { Id = Guid.NewGuid(), Type = "Movie" };
        File.WriteAllText(Path.Combine(dir, "E02.bad.nstrm"), "{bad json");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [duplicate.Id] = duplicate }, default);
        Assert(index.GetIssues().Any(i => i.Reason == "Failed to parse content"), "parse diagnostic");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [duplicate.Id] = duplicate }, default);
        Assert(index.GetIssues().Any(i => i.Reason == "空文件"), "zh empty file diagnostic");
        Assert(index.GetIssues().Any(i => i.Reason == "无匹配视频"), "zh unmatched diagnostic");
        Assert(index.GetIssues().Any(i => i.Reason == "内容解析失败"), "zh parse diagnostic");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
        AssertEqual(1, index.GetStatus().DuplicatePaths, "one shared path");
        AssertEqual(2, index.GetStatus().TotalMirrors, "shared files counted once");
        AssertEqual(2, index.GetIssues().Count(i => i.Kind == "DuplicatePath" && i.MirrorCount == 1), "both owners reported");
        var a = index.GetMirrorsForVersion(first.Id).Single();
        var b = index.GetMirrorsForVersion(duplicate.Id).Single();
        Assert(a.SourceId != b.SourceId && a.FilePath == b.FilePath, "per-owner IDs for shared sidecar");
        Assert(index.TryGetMirrorBySourceId(b.SourceId, out var owned) && owned.OwnerVersionId == duplicate.Id, "lookup by alternate ID");
        Assert(MissingVideoController.Absent(old[0].Path, false), "confirmed missing path");
        Assert(!MissingVideoController.Absent(first.Path, false), "protect existing media");
        Assert(!MissingVideoController.Absent(first.Path, true), "protect existing directory");
        var review = new MissingReview(first.Id, null, null, 0, 0, false, true);
        Assert(review.Eligible && !(review with { UserRows = 1 }).Eligible && !(review with { ManualLinks = 1 }).Eligible &&
            !(review with { HasDependents = true }).Eligible && !(review with { ConfirmedMissing = false }).Eligible, "maintenance guards");
        var lost = first with { Id = Guid.NewGuid(), Path = Path.Combine(root, "gone", "movie.mkv") };
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [lost.Id] = lost }, default);
        AssertEqual(1, index.GetStatus().FailedDirectories, "failed folder");
        Assert(index.GetIssues().Any(i => i.ItemId == lost.Id && i.Reason == "DirectoryNotFoundException"), "folder error details");
        Assert(MissingVideoController.Absent(lost.Path, true) && !MissingVideoController.Absent(lost.Path, false), "verify parent listing");
        Assert(!MissingVideoController.Absent(Path.Combine(root, "gone", "nested", "movie.mkv"), true), "protect offline root");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?>(), default, new Progress<double>(), inventory);
        AssertEqual(2, store.Load().Directories[dir].Videos.Count, "post-scan reconciles even with unchanged mtime");
        AssertEqual(0, index.GetStatus().MissingVideos, "removed candidates cleared");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [old[0].Id] = old[0] }, default);
        AssertEqual(0, index.GetMirrorsForVersion(old[0].Id).Count, "late update cannot steal mirror");
        AssertEqual(1, index.GetMirrorsForVersion(first.Id).Count, "original owner survives late update");
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?> { [second.Id] = null }, default);
        await index.UpdateAsync(new Dictionary<Guid, VideoFileDescriptor?>(), default, new Progress<double>(), inventory);
        AssertEqual(1, index.GetMirrorsForVersion(second.Id).Count, "reconcile restores missing event");
        try
        {
            store.Save(new(), DateTime.UtcNow, new CancellationToken(true));
            Assert(false, "cancelled scan should throw");
        }
        catch (OperationCanceledException)
        {
            Assert(store.Load().Directories.ContainsKey(dir), "cancelled full scan rolls back");
        }
    }
    finally
    {
        Directory.Delete(root, true);
    }
}

{
    Jellyfin.Database.Implementations.Entities.UserData History(int count, bool favorite, int day, int position) =>
        new() { ItemId = Guid.NewGuid(), UserId = Guid.Empty, CustomDataKey = "test", User = null, Item = null, PlayCount = count, IsFavorite = favorite,
            LastPlayedDate = new DateTime(2026, 1, day), PlaybackPositionTicks = position };
    var current = History(2, false, 5, 123);
    var oldData = History(6, true, 1, 999);
    oldData.Rating = 8;
    Assert(HistoryMigration.Merge([current, oldData], [current]), "merge history");
    Assert(current.PlayCount == 6 && current.IsFavorite && current.PlaybackPositionTicks == 123 &&
        current.Rating == 8, "keep max plays, favorite and newest resume");
    oldData.Rating = 6;
    Assert(!HistoryMigration.Merge([current, oldData], [current]) && current.Rating == 8, "protect conflicting ratings");
    oldData.Rating = null;
    oldData.Likes = false;
    current.Likes = true;
    Assert(!HistoryMigration.Merge([current, oldData], [current]), "protect conflicting likes");
    oldData.Likes = null;
    oldData.LastPlayedDate = new DateTime(2026, 2, 1);
    oldData.Played = true;
    oldData.PlaybackPositionTicks = 0;
    Assert(HistoryMigration.Merge([current, oldData], [current]) && current.Played &&
        current.PlaybackPositionTicks == 0, "finished playback supersedes old progress");
}

if (failures > 0)
{
    Console.Error.WriteLine($"Total failures: {failures}");
    return 1;
}

Console.WriteLine("All MultiSource tests passed.");
return 0;
