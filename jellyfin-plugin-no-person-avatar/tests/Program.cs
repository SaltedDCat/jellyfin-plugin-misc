using System.Reflection;
using Jellyfin.Data.Events;
using Jellyfin.Plugin.NoPersonAvatar;
using MediaBrowser.Controller.BaseItemManager;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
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

RunTest("BaseItemManager blocks Person image fetchers when enabled and delegates otherwise", () =>
{
    var enabled = true;
    var inner = new FakeBaseItemManager();
    var decorator = new NoPersonAvatarBaseItemManager(inner, () => enabled);
    var person = new Person { Name = "Alice" };
    var movie = new Movie { Name = "Sample Movie" };

    Assert(!decorator.IsImageFetcherEnabled(person, null, "TheMovieDb"), "Person image fetcher must be blocked when enabled.");
    Assert(decorator.IsImageFetcherEnabled(movie, null, "TheMovieDb"), "Movie image fetcher must remain allowed when enabled.");
    Assert(decorator.IsMetadataFetcherEnabled(person, null, "TheMovieDb"), "Person metadata fetcher must remain allowed.");

    enabled = false;
    Assert(decorator.IsImageFetcherEnabled(person, null, "TheMovieDb"), "Person image fetcher must be allowed when disabled.");
    Assert(inner.ImageCalls == 2, $"Expected 2 delegated image fetcher calls, got {inner.ImageCalls}.");
    Assert(inner.MetadataCalls == 1, $"Expected 1 delegated metadata fetcher call, got {inner.MetadataCalls}.");
});

await RunAsyncTest("ProviderManager blocks all Person image saves and remote queries when enabled", async () =>
{
    var enabled = true;
    var inner = new FakeProviderManager();
    var decorator = new NoPersonAvatarProviderManager(inner, NullLogger<NoPersonAvatarProviderManager>.Instance, () => enabled);
    var person = new Person { Name = "Bob" };
    var movie = new Movie { Name = "Sample Movie" };

    await decorator.SaveImage(person, "https://example.com/a.jpg", ImageType.Primary, 0, CancellationToken.None);
    var personStream = new TrackableMemoryStream();
    await decorator.SaveImage(person, personStream, "image/jpeg", ImageType.Primary, 0, CancellationToken.None);
    await decorator.SaveImage(person, "/tmp/src.jpg", "image/jpeg", ImageType.Primary, 0, false, CancellationToken.None);
    var remoteImages = await decorator.GetAvailableRemoteImages(person, new RemoteImageQuery("TheMovieDb"), CancellationToken.None);
    var providers = decorator.GetRemoteImageProviderInfo(person);

    Assert(personStream.IsDisposed, "Blocked person image stream must be disposed.");
    Assert(inner.SaveUrlCalls == 0 && inner.SaveStreamCalls == 0 && inner.SaveLocalCalls == 0, "Inner SaveImage must not be called for Person when enabled.");
    Assert(!remoteImages.Any(), "Remote images must be empty for Person when enabled.");
    Assert(!providers.Any(), "Remote image providers must be empty for Person when enabled.");

    await decorator.SaveImage(movie, "https://example.com/m.jpg", ImageType.Primary, 0, CancellationToken.None);
    Assert(inner.SaveUrlCalls == 1, "Movie SaveImage must be delegated when enabled.");

    enabled = false;
    await decorator.SaveImage(person, "https://example.com/a.jpg", ImageType.Primary, 0, CancellationToken.None);
    await decorator.SaveImage(person, new TrackableMemoryStream(), "image/jpeg", ImageType.Primary, 0, CancellationToken.None);
    await decorator.SaveImage(person, "/tmp/src.jpg", "image/jpeg", ImageType.Primary, 0, false, CancellationToken.None);
    var enabledRemoteImages = await decorator.GetAvailableRemoteImages(person, new RemoteImageQuery("TheMovieDb"), CancellationToken.None);
    var enabledProviders = decorator.GetRemoteImageProviderInfo(person);

    Assert(inner.SaveUrlCalls == 2 && inner.SaveStreamCalls == 1 && inner.SaveLocalCalls == 1, "Person SaveImage must be delegated when disabled.");
    Assert(enabledRemoteImages.Count() == 1, "Remote images must be delegated when disabled.");
    Assert(enabledProviders.Count() == 1, "Remote image providers must be delegated when disabled.");
});

RunTest("DecorateSingleton wraps implementation type, factory, and instance descriptors", () =>
{
    var servicesType = new ServiceCollection();
    servicesType.AddSingleton<IBaseItemManager, FakeBaseItemManager>();
    Services.DecorateSingleton<IBaseItemManager, NoPersonAvatarBaseItemManager>(servicesType);
    using (var provider = servicesType.BuildServiceProvider())
    {
        var resolved = provider.GetRequiredService<IBaseItemManager>();
        Assert(resolved is NoPersonAvatarBaseItemManager, "Type descriptor must be decorated.");
    }

    var servicesFactory = new ServiceCollection();
    servicesFactory.AddSingleton<IBaseItemManager>(_ => new FakeBaseItemManager());
    Services.DecorateSingleton<IBaseItemManager, NoPersonAvatarBaseItemManager>(servicesFactory);
    using (var provider = servicesFactory.BuildServiceProvider())
    {
        var resolved = provider.GetRequiredService<IBaseItemManager>();
        Assert(resolved is NoPersonAvatarBaseItemManager, "Factory descriptor must be decorated.");
    }

    var servicesInstance = new ServiceCollection();
    servicesInstance.AddSingleton<IBaseItemManager>(new FakeBaseItemManager());
    Services.DecorateSingleton<IBaseItemManager, NoPersonAvatarBaseItemManager>(servicesInstance);
    using (var provider = servicesInstance.BuildServiceProvider())
    {
        var resolved = provider.GetRequiredService<IBaseItemManager>();
        Assert(resolved is NoPersonAvatarBaseItemManager, "Instance descriptor must be decorated.");
    }
});

RunTest("People directory scan and cleanup deletes images, preserves nfo, removes empty dirs, and keeps root", () =>
{
    var root = Path.Combine(Path.GetTempPath(), $"no-person-avatar-test-{Guid.NewGuid():N}", "People");
    try
    {
        var actorWithNfo = Path.Combine(root, "A", "Alice");
        var actorImageOnly = Path.Combine(root, "B", "Bob");
        var nestedEmpty = Path.Combine(root, "C", "Carol");
        Directory.CreateDirectory(actorWithNfo);
        Directory.CreateDirectory(actorImageOnly);
        Directory.CreateDirectory(nestedEmpty);

        var jpg = Path.Combine(actorWithNfo, "folder.jpg");
        var nfo = Path.Combine(actorWithNfo, "person.nfo");
        var png = Path.Combine(actorImageOnly, "poster.png");
        var webp = Path.Combine(nestedEmpty, "thumb.webp");

        File.WriteAllBytes(jpg, new byte[100]);
        File.WriteAllText(nfo, "<person><name>Alice</name></person>");
        File.WriteAllBytes(png, new byte[250]);
        File.WriteAllBytes(webp, new byte[50]);

        var scan = PersonAvatarCleanupService.ScanPeopleDirectory(root);
        Assert(scan.FileCount == 3, $"Expected 3 image files, got {scan.FileCount}.");
        Assert(scan.TotalBytes == 400, $"Expected 400 bytes, got {scan.TotalBytes}.");

        var clean = PersonAvatarCleanupService.CleanPeopleDirectory(root, NullLogger.Instance);
        Assert(clean.DeletedFilesCount == 3, $"Expected 3 deleted files, got {clean.DeletedFilesCount}.");
        Assert(clean.FreedBytes == 400, $"Expected 400 freed bytes, got {clean.FreedBytes}.");
        Assert(clean.FailedFilesCount == 0, $"Expected 0 failed files, got {clean.FailedFilesCount}.");
        Assert(clean.RemovedEmptyDirsCount == 4, $"Expected 4 removed empty dirs (Bob, B, Carol, C), got {clean.RemovedEmptyDirsCount}.");

        Assert(!File.Exists(jpg) && !File.Exists(png) && !File.Exists(webp), "Image files must be deleted.");
        Assert(File.Exists(nfo), "person.nfo must be preserved.");
        Assert(Directory.Exists(root), "Root People directory must be preserved.");
        Assert(Directory.Exists(actorWithNfo), "Directory containing person.nfo must be preserved.");
        Assert(!Directory.Exists(actorImageOnly) && !Directory.Exists(Path.Combine(root, "B")), "Empty B/Bob dirs must be removed.");
        Assert(!Directory.Exists(nestedEmpty) && !Directory.Exists(Path.Combine(root, "C")), "Empty C/Carol dirs must be removed.");
    }
    finally
    {
        var parent = Directory.GetParent(root)?.FullName;
        if (parent is not null && Directory.Exists(parent))
        {
            Directory.Delete(parent, true);
        }
    }
});

Console.WriteLine($"ALL {passed} TESTS PASSED.");

sealed class FakeBaseItemManager : IBaseItemManager
{
    public int MetadataCalls { get; private set; }
    public int ImageCalls { get; private set; }

    public bool IsMetadataFetcherEnabled(BaseItem baseItem, TypeOptions? libraryTypeOptions, string name)
    {
        MetadataCalls++;
        return true;
    }

    public bool IsImageFetcherEnabled(BaseItem baseItem, TypeOptions? libraryTypeOptions, string name)
    {
        ImageCalls++;
        return true;
    }
}

sealed class TrackableMemoryStream : MemoryStream
{
    public bool IsDisposed { get; private set; }

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return base.DisposeAsync();
    }
}

sealed class FakeProviderManager : IProviderManager
{
    public int SaveUrlCalls { get; private set; }
    public int SaveStreamCalls { get; private set; }
    public int SaveLocalCalls { get; private set; }

    public event EventHandler<GenericEventArgs<BaseItem>>? RefreshStarted;
    public event EventHandler<GenericEventArgs<BaseItem>>? RefreshCompleted;
    public event EventHandler<GenericEventArgs<Tuple<BaseItem, double>>>? RefreshProgress;

    public void QueueRefresh(Guid itemId, MetadataRefreshOptions options, RefreshPriority priority) { }
    public Task RefreshFullItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<ItemUpdateType> RefreshSingleItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) => Task.FromResult(ItemUpdateType.None);

    public Task SaveImage(BaseItem item, string url, ImageType type, int? imageIndex, CancellationToken cancellationToken)
    {
        SaveUrlCalls++;
        return Task.CompletedTask;
    }

    public Task SaveImage(BaseItem item, Stream source, string mimeType, ImageType type, int? imageIndex, CancellationToken cancellationToken)
    {
        SaveStreamCalls++;
        return Task.CompletedTask;
    }

    public Task SaveImage(BaseItem item, string source, string mimeType, ImageType type, int? imageIndex, bool? saveLocallyWithMedia, CancellationToken cancellationToken)
    {
        SaveLocalCalls++;
        return Task.CompletedTask;
    }

    public Task SaveImage(Stream source, string mimeType, string path) => Task.CompletedTask;

    public void AddParts(
        IEnumerable<IImageProvider> imageProviders,
        IEnumerable<IMetadataService> metadataServices,
        IEnumerable<IMetadataProvider> metadataProviders,
        IEnumerable<IMetadataSaver> metadataSavers,
        IEnumerable<IExternalId> externalIds,
        IEnumerable<IExternalUrlProvider> externalUrlProviders) { }

    public Task<IEnumerable<RemoteImageInfo>> GetAvailableRemoteImages(BaseItem item, RemoteImageQuery query, CancellationToken cancellationToken)
        => Task.FromResult<IEnumerable<RemoteImageInfo>>([new RemoteImageInfo { Url = "https://example.com/p.jpg" }]);

    public IEnumerable<ImageProviderInfo> GetRemoteImageProviderInfo(BaseItem item)
        => [new ImageProviderInfo("TheMovieDb", [ImageType.Primary])];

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
    public Task<IEnumerable<RemoteSearchResult>> GetRemoteSearchResults<TItemType, TLookupType>(RemoteSearchQuery<TLookupType> searchInfo, CancellationToken cancellationToken) where TItemType : BaseItem, new() where TLookupType : ItemLookupInfo => Task.FromResult<IEnumerable<RemoteSearchResult>>([]);
    public HashSet<Guid> GetRefreshQueue() => [];
    public void OnRefreshStart(BaseItem item) => RefreshStarted?.Invoke(this, new GenericEventArgs<BaseItem>(item));
    public void OnRefreshProgress(BaseItem item, double progress) => RefreshProgress?.Invoke(this, new GenericEventArgs<Tuple<BaseItem, double>>(Tuple.Create(item, progress)));
    public void OnRefreshComplete(BaseItem item) => RefreshCompleted?.Invoke(this, new GenericEventArgs<BaseItem>(item));
    public double? GetRefreshProgress(Guid id) => null;
}
