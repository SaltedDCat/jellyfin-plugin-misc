using System.Collections.Concurrent;
using Jellyfin.Data.Events;
using MediaBrowser.Controller.BaseItemManager;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoPersonAvatar;

public sealed class NoPersonAvatarBaseItemManager : IBaseItemManager
{
    private readonly IBaseItemManager _inner;
    private readonly Func<bool> _isEnabled;

    public NoPersonAvatarBaseItemManager(IBaseItemManager inner)
        : this(inner, () => Plugin.Settings.Enabled)
    {
    }

    internal NoPersonAvatarBaseItemManager(IBaseItemManager inner, Func<bool> isEnabled)
    {
        _inner = inner;
        _isEnabled = isEnabled;
    }

    public bool IsMetadataFetcherEnabled(BaseItem baseItem, TypeOptions? libraryTypeOptions, string name)
        => _inner.IsMetadataFetcherEnabled(baseItem, libraryTypeOptions, name);

    public bool IsImageFetcherEnabled(BaseItem baseItem, TypeOptions? libraryTypeOptions, string name)
    {
        if (_isEnabled() && baseItem is Person)
        {
            return false;
        }

        return _inner.IsImageFetcherEnabled(baseItem, libraryTypeOptions, name);
    }
}

public sealed class NoPersonAvatarProviderManager : IProviderManager
{
    private readonly IProviderManager _inner;
    private readonly ILogger<NoPersonAvatarProviderManager> _logger;
    private readonly Func<bool> _isEnabled;

    public NoPersonAvatarProviderManager(IProviderManager inner, ILogger<NoPersonAvatarProviderManager> logger)
        : this(inner, logger, () => Plugin.Settings.Enabled)
    {
    }

    internal NoPersonAvatarProviderManager(
        IProviderManager inner,
        ILogger<NoPersonAvatarProviderManager> logger,
        Func<bool> isEnabled)
    {
        _inner = inner;
        _logger = logger;
        _isEnabled = isEnabled;
    }

    public event EventHandler<GenericEventArgs<BaseItem>> RefreshStarted
    {
        add => _inner.RefreshStarted += value;
        remove => _inner.RefreshStarted -= value;
    }

    public event EventHandler<GenericEventArgs<BaseItem>> RefreshCompleted
    {
        add => _inner.RefreshCompleted += value;
        remove => _inner.RefreshCompleted -= value;
    }

    public event EventHandler<GenericEventArgs<Tuple<BaseItem, double>>> RefreshProgress
    {
        add => _inner.RefreshProgress += value;
        remove => _inner.RefreshProgress -= value;
    }

    public void QueueRefresh(Guid itemId, MetadataRefreshOptions options, RefreshPriority priority)
        => _inner.QueueRefresh(itemId, options, priority);

    public Task RefreshFullItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => _inner.RefreshFullItem(item, options, cancellationToken);

    public Task<ItemUpdateType> RefreshSingleItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => _inner.RefreshSingleItem(item, options, cancellationToken);

    public Task SaveImage(BaseItem item, string url, ImageType type, int? imageIndex, CancellationToken cancellationToken)
    {
        if (_isEnabled() && item is Person)
        {
            _logger.LogDebug("Blocked saving remote {ImageType} image URL for person {Name} ({Id})", type, item.Name, item.Id);
            return Task.CompletedTask;
        }

        return _inner.SaveImage(item, url, type, imageIndex, cancellationToken);
    }

    public async Task SaveImage(BaseItem item, Stream source, string mimeType, ImageType type, int? imageIndex, CancellationToken cancellationToken)
    {
        if (_isEnabled() && item is Person)
        {
            _logger.LogDebug("Blocked saving stream {ImageType} image for person {Name} ({Id})", type, item.Name, item.Id);
            if (source is not null)
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }

            return;
        }

        await _inner.SaveImage(item, source, mimeType, type, imageIndex, cancellationToken).ConfigureAwait(false);
    }

    public Task SaveImage(BaseItem item, string source, string mimeType, ImageType type, int? imageIndex, bool? saveLocallyWithMedia, CancellationToken cancellationToken)
    {
        if (_isEnabled() && item is Person)
        {
            _logger.LogDebug("Blocked saving local file {ImageType} image for person {Name} ({Id})", type, item.Name, item.Id);
            return Task.CompletedTask;
        }

        return _inner.SaveImage(item, source, mimeType, type, imageIndex, saveLocallyWithMedia, cancellationToken);
    }

    public Task SaveImage(Stream source, string mimeType, string path)
        => _inner.SaveImage(source, mimeType, path);

    public void AddParts(
        IEnumerable<IImageProvider> imageProviders,
        IEnumerable<IMetadataService> metadataServices,
        IEnumerable<IMetadataProvider> metadataProviders,
        IEnumerable<IMetadataSaver> metadataSavers,
        IEnumerable<IExternalId> externalIds,
        IEnumerable<IExternalUrlProvider> externalUrlProviders)
        => _inner.AddParts(imageProviders, metadataServices, metadataProviders, metadataSavers, externalIds, externalUrlProviders);

    public Task<IEnumerable<RemoteImageInfo>> GetAvailableRemoteImages(BaseItem item, RemoteImageQuery query, CancellationToken cancellationToken)
    {
        if (_isEnabled() && item is Person)
        {
            return Task.FromResult<IEnumerable<RemoteImageInfo>>(Array.Empty<RemoteImageInfo>());
        }

        return _inner.GetAvailableRemoteImages(item, query, cancellationToken);
    }

    public IEnumerable<ImageProviderInfo> GetRemoteImageProviderInfo(BaseItem item)
    {
        if (_isEnabled() && item is Person)
        {
            return Array.Empty<ImageProviderInfo>();
        }

        return _inner.GetRemoteImageProviderInfo(item);
    }

    public IEnumerable<IImageProvider> GetImageProviders(BaseItem item, ImageRefreshOptions refreshOptions)
        => _inner.GetImageProviders(item, refreshOptions);

    public IEnumerable<IMetadataProvider<T>> GetMetadataProviders<T>(BaseItem item, LibraryOptions libraryOptions)
        where T : BaseItem
        => _inner.GetMetadataProviders<T>(item, libraryOptions);

    public IEnumerable<IMetadataProvider<T>> GetMetadataProviders<T>(BaseItem item, LibraryOptions libraryOptions, bool includeDisabled)
        where T : BaseItem
        => _inner.GetMetadataProviders<T>(item, libraryOptions, includeDisabled);

    public IEnumerable<IMetadataSaver> GetMetadataSavers(BaseItem item, LibraryOptions libraryOptions)
        => _inner.GetMetadataSavers(item, libraryOptions);

    public MetadataPluginSummary[] GetAllMetadataPlugins()
        => _inner.GetAllMetadataPlugins();

    public IEnumerable<ExternalUrl> GetExternalUrls(BaseItem item)
        => _inner.GetExternalUrls(item);

    public IEnumerable<ExternalIdInfo> GetExternalIdInfos(IHasProviderIds item)
        => _inner.GetExternalIdInfos(item);

    public Task SaveMetadataAsync(BaseItem item, ItemUpdateType updateType)
        => _inner.SaveMetadataAsync(item, updateType);

    public Task SaveMetadataAsync(BaseItem item, ItemUpdateType updateType, IEnumerable<string> savers)
        => _inner.SaveMetadataAsync(item, updateType, savers);

    public MetadataOptions GetMetadataOptions(BaseItem item)
        => _inner.GetMetadataOptions(item);

    public Task<IEnumerable<RemoteSearchResult>> GetRemoteSearchResults<TItemType, TLookupType>(
        RemoteSearchQuery<TLookupType> searchInfo,
        CancellationToken cancellationToken)
        where TItemType : BaseItem, new()
        where TLookupType : ItemLookupInfo
        => _inner.GetRemoteSearchResults<TItemType, TLookupType>(searchInfo, cancellationToken);

    public HashSet<Guid> GetRefreshQueue()
        => _inner.GetRefreshQueue();

    public void OnRefreshStart(BaseItem item)
        => _inner.OnRefreshStart(item);

    public void OnRefreshProgress(BaseItem item, double progress)
        => _inner.OnRefreshProgress(item, progress);

    public void OnRefreshComplete(BaseItem item)
        => _inner.OnRefreshComplete(item);

    public double? GetRefreshProgress(Guid id)
        => _inner.GetRefreshProgress(id);
}

public sealed class NoPersonAvatarImageFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly Func<bool> _isEnabled;

    public NoPersonAvatarImageFilter(ILibraryManager libraryManager)
        : this(libraryManager, () => Plugin.Settings.Enabled)
    {
    }

    internal NoPersonAvatarImageFilter(ILibraryManager libraryManager, Func<bool> isEnabled)
    {
        _libraryManager = libraryManager;
        _isEnabled = isEnabled;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (_isEnabled() && ShouldBlock(context.HttpContext))
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next().ConfigureAwait(false);
    }

    private bool ShouldBlock(HttpContext httpContext)
    {
        var method = httpContext.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            return false;
        }

        var routeValues = httpContext.Request.RouteValues;
        if (!routeValues.TryGetValue("imageType", out var imageTypeObj)
            || !Enum.TryParse<ImageType>(imageTypeObj?.ToString(), true, out var imageType))
        {
            return false;
        }

        var imageIndex = 0;
        if (routeValues.TryGetValue("imageIndex", out var imageIndexObj)
            && imageIndexObj is not null
            && int.TryParse(imageIndexObj.ToString(), out var parsedIndex))
        {
            imageIndex = parsedIndex;
        }

        Person? person = null;
        if (routeValues.TryGetValue("itemId", out var itemIdObj)
            && Guid.TryParse(itemIdObj?.ToString(), out var itemId))
        {
            person = _libraryManager.GetItemById(itemId) as Person;
        }
        else if (routeValues.TryGetValue("name", out var nameObj)
            && nameObj?.ToString() is { Length: > 0 } personName
            && httpContext.Request.Path.Value?.Contains("/Persons/", StringComparison.OrdinalIgnoreCase) == true)
        {
            person = _libraryManager.GetPerson(personName);
        }

        if (person is null)
        {
            return false;
        }

        var info = person.GetImageInfo(imageType, imageIndex);
        return info is not null && !info.IsLocalFile;
    }
}

public sealed class PersonImageUrlCleanerHostedService : IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PersonImageUrlCleanerHostedService> _logger;
    private readonly Func<bool> _isEnabled;
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();

    public PersonImageUrlCleanerHostedService(
        ILibraryManager libraryManager,
        ILogger<PersonImageUrlCleanerHostedService> logger)
        : this(libraryManager, logger, () => Plugin.Settings.Enabled)
    {
    }

    internal PersonImageUrlCleanerHostedService(
        ILibraryManager libraryManager,
        ILogger<PersonImageUrlCleanerHostedService> logger,
        Func<bool> isEnabled)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _isEnabled = isEnabled;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemChanged;
        _libraryManager.ItemUpdated -= OnItemChanged;
        return Task.CompletedTask;
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (!_isEnabled() || e.Item is not Person person)
        {
            return;
        }

        var currentImages = person.ImageInfos;
        if (currentImages is null || currentImages.Length == 0)
        {
            return;
        }

        var remoteImages = currentImages.Where(i => i is not null && !i.IsLocalFile).ToArray();
        if (remoteImages.Length == 0)
        {
            return;
        }

        if (!_inFlight.TryAdd(person.Id, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                person.RemoveImages(remoteImages);
                await person.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
                _logger.LogDebug("Stripped {Count} remote image URL(s) from person {Name} ({Id})", remoteImages.Length, person.Name, person.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to strip remote image URLs from person {Name} ({Id})", person.Name, person.Id);
            }
            finally
            {
                _inFlight.TryRemove(person.Id, out _);
            }
        });
    }
}
