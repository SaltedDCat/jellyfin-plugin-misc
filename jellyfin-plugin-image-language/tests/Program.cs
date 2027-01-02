using Jellyfin.Data.Events;
using Jellyfin.Plugin.ImageLanguage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

var passed = 0;

void RunTest(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine($"PASS: {name}");
}

async Task RunAsyncTest(string name, Func<Task> test)
{
    await test();
    passed++;
    Console.WriteLine($"PASS: {name}");
}

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException($"Assertion failed: {message}");
    }
}

void AssertSequence(IEnumerable<string> actual, params string[] expected)
{
    var a = actual.ToArray();
    if (!a.SequenceEqual(expected, StringComparer.Ordinal))
    {
        throw new InvalidOperationException($"Sequence mismatch. Expected [{string.Join(", ", expected)}], got [{string.Join(", ", a)}].");
    }
}

RemoteImageInfo Img(string url, string? lang, ImageType type = ImageType.Primary, string provider = "TheMovieDb", double? rating = null, int? votes = null)
    => new()
    {
        Url = url,
        Language = lang ?? string.Empty,
        Type = type,
        ProviderName = provider,
        CommunityRating = rating,
        VoteCount = votes
    };

await RunAsyncTest("Unconfigured library passes through unchanged", async () =>
{
    var libA = Guid.NewGuid();
    var libB = Guid.NewGuid();
    var source = new[]
    {
        Img("en", "en"),
        Img("ja", "ja"),
        Img("zh", "zh")
    };
    var inner = new FakeProviderManager(source);
    var config = new Configuration
    {
        Enabled = true,
        ApplyToManualSearch = true,
        LibraryRules =
        [
            new LibraryImageLanguageRule { LibraryId = libA.ToString(), LibraryName = "Bangumi", DefaultLanguages = "ja, zh" }
        ]
    };
    var decorator = new ImageLanguageProviderManager(
        inner,
        NullLogger<ImageLanguageProviderManager>.Instance,
        () => config,
        _ => [libB],
        _ => "ja",
        _ => "zh");

    var result = (await decorator.GetAvailableRemoteImages(new Series { Name = "Show" }, new RemoteImageQuery("TheMovieDb") { IncludeAllLanguages = true }, CancellationToken.None)).ToList();
    AssertSequence(result.Select(i => i.Url), "en", "ja", "zh");
});

await RunAsyncTest("Disabled plugin passes through unchanged", async () =>
{
    var libA = Guid.NewGuid();
    var source = new[]
    {
        Img("en", "en"),
        Img("ja", "ja")
    };
    var inner = new FakeProviderManager(source);
    var config = new Configuration
    {
        Enabled = false,
        ApplyToManualSearch = true,
        LibraryRules =
        [
            new LibraryImageLanguageRule { LibraryId = libA.ToString(), LibraryName = "Bangumi", DefaultLanguages = "ja, en" }
        ]
    };
    var decorator = new ImageLanguageProviderManager(
        inner,
        NullLogger<ImageLanguageProviderManager>.Instance,
        () => config,
        _ => [libA],
        _ => "ja",
        _ => "zh");

    var result = (await decorator.GetAvailableRemoteImages(new Series { Name = "Show" }, new RemoteImageQuery("TheMovieDb") { IncludeAllLanguages = true }, CancellationToken.None)).ToList();
    AssertSequence(result.Select(i => i.Url), "en", "ja");
});

RunTest("Custom language ordering and rating/vote tiebreakers", () =>
{
    var rule = new LibraryImageLanguageRule { DefaultLanguages = "ja, zh, en, none" };
    var images = new[]
    {
        Img("fr", "fr", rating: 10, votes: 100),
        Img("none", "", rating: 9, votes: 50),
        Img("en-low", "en", rating: 6.0, votes: 10),
        Img("en-high-votes", "en", rating: 7.04, votes: 20),
        Img("en-low-votes", "en", rating: 7.02, votes: 5),
        Img("zh", "zh", rating: 5, votes: 2),
        Img("ja-top", "ja", rating: 8.5, votes: 1),
        Img("ja-second", "ja", rating: 7.0, votes: 99)
    };

    var ranked = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "zh", includeAllLanguages: true);
    AssertSequence(
        ranked.Select(i => i.Url),
        "ja-top", "ja-second", "zh", "en-high-votes", "en-low-votes", "en-low", "none", "fr");
});

RunTest("Primary subtag zh matches zh, zh-CN, and zh-TW", () =>
{
    var rule = new LibraryImageLanguageRule { DefaultLanguages = "zh, en" };
    var images = new[]
    {
        Img("en", "en", rating: 9),
        Img("zh-tw", "zh-TW", rating: 7),
        Img("zh-cn", "zh-CN", rating: 8),
        Img("zh-plain", "zh", rating: 6)
    };

    var ranked = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "zh-cn", includeAllLanguages: true);
    AssertSequence(ranked.Select(i => i.Url), "zh-cn", "zh-tw", "zh-plain", "en");
});

RunTest("Original placeholder matches direct and regional-to-base original language", () =>
{
    var rule = new LibraryImageLanguageRule { DefaultLanguages = "original, en" };
    var images = new[]
    {
        Img("en", "en", rating: 9),
        Img("ko", "ko", rating: 8),
        Img("ja", "ja", rating: 6)
    };

    var ranked = ImageLanguageRanker.Apply(images, rule, originalLanguage: "ja-JP", preferredLanguage: "zh", includeAllLanguages: true);
    AssertSequence(ranked.Select(i => i.Url), "ja", "en", "ko");

    var series = new Series { Name = "Anime", OriginalLanguage = "ja" };
    Assert(ImageLanguageRanker.ResolveOriginalLanguage(series) == "ja", "Expected direct Series.OriginalLanguage to resolve.");
});

RunTest("Preferred placeholder resolves effective metadata language", () =>
{
    var rule = new LibraryImageLanguageRule { DefaultLanguages = "preferred, none, en" };
    var images = new[]
    {
        Img("en", "en", rating: 9),
        Img("none", "", rating: 4),
        Img("de", "de", rating: 5)
    };

    var ranked = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "de", includeAllLanguages: true);
    AssertSequence(ranked.Select(i => i.Url), "de", "none", "en");
});

RunTest("None aliases match language-neutral images", () =>
{
    foreach (var alias in new[] { "none", "null", "blank", "textless", "empty", "xx" })
    {
        var rule = new LibraryImageLanguageRule { DefaultLanguages = $"{alias}, en" };
        var images = new[]
        {
            Img("en", "en", rating: 9),
            Img("blank", "", rating: 1)
        };
        var ranked = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "en", includeAllLanguages: true);
        AssertSequence(ranked.Select(i => i.Url), "blank", "en");
    }
});

RunTest("Per-image-type overrides apply independently within same response", () =>
{
    var rule = new LibraryImageLanguageRule
    {
        DefaultLanguages = "ja, zh, en",
        ImageTypeOverrides =
        [
            new ImageTypeLanguageOverride { ImageType = "Logo", Languages = "en, none" },
            new ImageTypeLanguageOverride { ImageType = "Backdrop", Languages = "none" }
        ]
    };

    var images = new[]
    {
        Img("p-en", "en", ImageType.Primary),
        Img("p-ja", "ja", ImageType.Primary),
        Img("l-ja", "ja", ImageType.Logo),
        Img("l-none", "", ImageType.Logo),
        Img("l-en", "en", ImageType.Logo),
        Img("b-en", "en", ImageType.Backdrop),
        Img("b-none", "", ImageType.Backdrop)
    };

    var rankedAll = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "zh", includeAllLanguages: true);
    AssertSequence(rankedAll.Select(i => i.Url), "p-ja", "l-en", "b-none", "l-none", "p-en", "l-ja", "b-en");

    var rankedFiltered = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "zh", includeAllLanguages: false);
    AssertSequence(rankedFiltered.Select(i => i.Url), "p-ja", "l-en", "b-none", "l-none", "p-en");
});

await RunAsyncTest("Manual search with ApplyToManualSearch fetches all, filters to configured tokens, and ranks", async () =>
{
    var libId = Guid.NewGuid();
    var inner = new FakeProviderManager(
    [
        Img("fr", "fr"),
        Img("en", "en"),
        Img("zh", "zh"),
        Img("ja", "ja")
    ]);
    var config = new Configuration
    {
        Enabled = true,
        ApplyToManualSearch = true,
        LibraryRules =
        [
            new LibraryImageLanguageRule { LibraryId = libId.ToString("N"), LibraryName = "Bangumi", DefaultLanguages = "ja, zh" }
        ]
    };
    var decorator = new ImageLanguageProviderManager(
        inner,
        NullLogger<ImageLanguageProviderManager>.Instance,
        () => config,
        _ => [libId],
        _ => "ja",
        _ => "zh");

    var query = new RemoteImageQuery("TheMovieDb") { IncludeAllLanguages = false, ImageType = ImageType.Primary, IncludeDisabledProviders = true };
    var result = (await decorator.GetAvailableRemoteImages(new Movie { Name = "Film" }, query, CancellationToken.None)).ToList();

    Assert(inner.LastQuery is not null && inner.LastQuery.IncludeAllLanguages, "Expected inner query to force IncludeAllLanguages=true.");
    Assert(inner.LastQuery!.IncludeDisabledProviders, "Expected IncludeDisabledProviders to be preserved.");
    Assert(inner.LastQuery!.ImageType == ImageType.Primary, "Expected ImageType to be preserved.");
    AssertSequence(result.Select(i => i.Url), "ja", "zh");
});

await RunAsyncTest("Manual search with ApplyToManualSearch=false passes through unchanged", async () =>
{
    var libId = Guid.NewGuid();
    var inner = new FakeProviderManager([Img("en", "en"), Img("ja", "ja")]);
    var config = new Configuration
    {
        Enabled = true,
        ApplyToManualSearch = false,
        LibraryRules =
        [
            new LibraryImageLanguageRule { LibraryId = libId.ToString(), LibraryName = "Bangumi", DefaultLanguages = "ja" }
        ]
    };
    var decorator = new ImageLanguageProviderManager(
        inner,
        NullLogger<ImageLanguageProviderManager>.Instance,
        () => config,
        _ => [libId]);

    var query = new RemoteImageQuery("TheMovieDb") { IncludeAllLanguages = false };
    var result = (await decorator.GetAvailableRemoteImages(new Movie { Name = "Film" }, query, CancellationToken.None)).ToList();

    Assert(inner.LastQuery is not null && !inner.LastQuery.IncludeAllLanguages, "Expected IncludeAllLanguages=false to be passed through.");
    AssertSequence(result.Select(i => i.Url), "en", "ja");
});

RunTest("Multi-provider grouping order is preserved", () =>
{
    var rule = new LibraryImageLanguageRule { DefaultLanguages = "ja, en" };
    var images = new[]
    {
        Img("tvdb-en", "en", provider: "TheTVDB"),
        Img("tmdb-en", "en", provider: "TheMovieDb"),
        Img("tvdb-ja", "ja", provider: "TheTVDB"),
        Img("tmdb-ja", "ja", provider: "TheMovieDb")
    };

    var ranked = ImageLanguageRanker.Apply(images, rule, originalLanguage: null, preferredLanguage: "en", includeAllLanguages: true);
    AssertSequence(ranked.Select(i => i.Url), "tvdb-ja", "tvdb-en", "tmdb-ja", "tmdb-en");
});

RunTest("DI DecorateSingleton wraps IProviderManager with ImageLanguageProviderManager", () =>
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IProviderManager>(new FakeProviderManager([]));
    Services.DecorateSingleton<IProviderManager, ImageLanguageProviderManager>(services);

    using var provider = services.BuildServiceProvider();
    var resolved = provider.GetRequiredService<IProviderManager>();
    Assert(resolved is ImageLanguageProviderManager, $"Expected ImageLanguageProviderManager, got {resolved.GetType().FullName}.");
});

Console.WriteLine($"ALL {passed} TESTS PASSED");

sealed class FakeProviderManager(IEnumerable<RemoteImageInfo> images) : IProviderManager
{
    public RemoteImageQuery? LastQuery { get; private set; }

#pragma warning disable CS0067
    public event EventHandler<GenericEventArgs<BaseItem>>? RefreshStarted;
    public event EventHandler<GenericEventArgs<BaseItem>>? RefreshCompleted;
    public event EventHandler<GenericEventArgs<Tuple<BaseItem, double>>>? RefreshProgress;
#pragma warning restore CS0067

    public Task<IEnumerable<RemoteImageInfo>> GetAvailableRemoteImages(BaseItem item, RemoteImageQuery query, CancellationToken cancellationToken)
    {
        LastQuery = query;
        return Task.FromResult(images);
    }

    public void QueueRefresh(Guid itemId, MetadataRefreshOptions options, RefreshPriority priority) => throw new NotImplementedException();
    public Task RefreshFullItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task<ItemUpdateType> RefreshSingleItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task SaveImage(BaseItem item, string url, ImageType type, int? imageIndex, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task SaveImage(BaseItem item, Stream source, string mimeType, ImageType type, int? imageIndex, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task SaveImage(BaseItem item, string source, string mimeType, ImageType type, int? imageIndex, bool? saveLocallyWithMedia, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task SaveImage(Stream source, string mimeType, string path) => throw new NotImplementedException();
    public void AddParts(IEnumerable<IImageProvider> imageProviders, IEnumerable<IMetadataService> metadataServices, IEnumerable<IMetadataProvider> metadataProviders, IEnumerable<IMetadataSaver> metadataSavers, IEnumerable<IExternalId> externalIds, IEnumerable<IExternalUrlProvider> externalUrlProviders) => throw new NotImplementedException();
    public IEnumerable<ImageProviderInfo> GetRemoteImageProviderInfo(BaseItem item) => [];
    public IEnumerable<IImageProvider> GetImageProviders(BaseItem item, ImageRefreshOptions refreshOptions) => [];
    public IEnumerable<IMetadataProvider<T>> GetMetadataProviders<T>(BaseItem item, LibraryOptions libraryOptions) where T : BaseItem => [];
    public IEnumerable<IMetadataProvider<T>> GetMetadataProviders<T>(BaseItem item, LibraryOptions libraryOptions, bool includeDisabled) where T : BaseItem => [];
    public IEnumerable<IMetadataSaver> GetMetadataSavers(BaseItem item, LibraryOptions libraryOptions) => [];
    public MetadataPluginSummary[] GetAllMetadataPlugins() => [];
    public IEnumerable<ExternalUrl> GetExternalUrls(BaseItem item) => [];
    public IEnumerable<ExternalIdInfo> GetExternalIdInfos(IHasProviderIds item) => [];
    public Task SaveMetadataAsync(BaseItem item, ItemUpdateType updateType) => Task.CompletedTask;
    public Task SaveMetadataAsync(BaseItem item, ItemUpdateType updateType, IEnumerable<string> savers) => Task.CompletedTask;
    public MetadataOptions GetMetadataOptions(BaseItem item) => new();
    public Task<IEnumerable<RemoteSearchResult>> GetRemoteSearchResults<TItemType, TLookupType>(RemoteSearchQuery<TLookupType> searchInfo, CancellationToken cancellationToken) where TItemType : BaseItem, new() where TLookupType : ItemLookupInfo => throw new NotImplementedException();
    public HashSet<Guid> GetRefreshQueue() => [];
    public void OnRefreshStart(BaseItem item) { }
    public void OnRefreshProgress(BaseItem item, double progress) { }
    public void OnRefreshComplete(BaseItem item) { }
    public double? GetRefreshProgress(Guid id) => null;
}
