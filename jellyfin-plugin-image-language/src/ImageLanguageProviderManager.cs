using Jellyfin.Data.Events;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImageLanguage;

public sealed class ImageLanguageProviderManager : IProviderManager
{
    private readonly IProviderManager _inner;
    private readonly ILogger<ImageLanguageProviderManager> _logger;
    private readonly Func<Configuration> _getConfig;
    private readonly Func<BaseItem, IReadOnlyList<Guid>> _getCollectionFolderIds;
    private readonly Func<BaseItem, string?> _getOriginalLanguage;
    private readonly Func<BaseItem, string?> _getPreferredLanguage;

    public ImageLanguageProviderManager(
        IProviderManager inner,
        IServiceProvider serviceProvider,
        ILogger<ImageLanguageProviderManager> logger)
        : this(
            inner,
            logger,
            () => Plugin.Settings,
            item => GetCollectionFolderIds(serviceProvider, item),
            ImageLanguageRanker.ResolveOriginalLanguage,
            ImageLanguageRanker.ResolvePreferredLanguage)
    {
    }

    internal ImageLanguageProviderManager(
        IProviderManager inner,
        ILogger<ImageLanguageProviderManager> logger,
        Func<Configuration> getConfig,
        Func<BaseItem, IReadOnlyList<Guid>> getCollectionFolderIds,
        Func<BaseItem, string?>? getOriginalLanguage = null,
        Func<BaseItem, string?>? getPreferredLanguage = null)
    {
        _inner = inner;
        _logger = logger;
        _getConfig = getConfig;
        _getCollectionFolderIds = getCollectionFolderIds;
        _getOriginalLanguage = getOriginalLanguage ?? ImageLanguageRanker.ResolveOriginalLanguage;
        _getPreferredLanguage = getPreferredLanguage ?? ImageLanguageRanker.ResolvePreferredLanguage;
    }

    private static IReadOnlyList<Guid> GetCollectionFolderIds(IServiceProvider serviceProvider, BaseItem item)
    {
        var libraryManager = serviceProvider.GetService<ILibraryManager>();
        if (libraryManager is null)
        {
            return [];
        }

        return libraryManager.GetCollectionFolders(item)
            .Select(f => f.Id)
            .ToArray();
    }

    private static LibraryImageLanguageRule? FindMatchingRule(
        Configuration config,
        IReadOnlyList<Guid> collectionFolderIds)
    {
        if (config.LibraryRules is null || config.LibraryRules.Count == 0 || collectionFolderIds.Count == 0)
        {
            return null;
        }

        foreach (var rule in config.LibraryRules)
        {
            if (rule is null || !Guid.TryParse(rule.LibraryId, out var ruleLibraryId))
            {
                continue;
            }

            for (var i = 0; i < collectionFolderIds.Count; i++)
            {
                if (collectionFolderIds[i] == ruleLibraryId)
                {
                    return rule;
                }
            }
        }

        return null;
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
        => _inner.SaveImage(item, url, type, imageIndex, cancellationToken);

    public Task SaveImage(BaseItem item, Stream source, string mimeType, ImageType type, int? imageIndex, CancellationToken cancellationToken)
        => _inner.SaveImage(item, source, mimeType, type, imageIndex, cancellationToken);

    public Task SaveImage(BaseItem item, string source, string mimeType, ImageType type, int? imageIndex, bool? saveLocallyWithMedia, CancellationToken cancellationToken)
        => _inner.SaveImage(item, source, mimeType, type, imageIndex, saveLocallyWithMedia, cancellationToken);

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

    public async Task<IEnumerable<RemoteImageInfo>> GetAvailableRemoteImages(
        BaseItem item,
        RemoteImageQuery query,
        CancellationToken cancellationToken)
    {
        var config = _getConfig();
        if (config is null || !config.Enabled || item is null || query is null)
        {
            return await _inner.GetAvailableRemoteImages(item!, query!, cancellationToken).ConfigureAwait(false);
        }

        if (!query.IncludeAllLanguages && !config.ApplyToManualSearch)
        {
            return await _inner.GetAvailableRemoteImages(item, query, cancellationToken).ConfigureAwait(false);
        }

        var folderIds = _getCollectionFolderIds(item);
        var rule = FindMatchingRule(config, folderIds);
        if (!ImageLanguageRanker.HasAnyRule(rule))
        {
            return await _inner.GetAvailableRemoteImages(item, query, cancellationToken).ConfigureAwait(false);
        }

        var effectiveQuery = query.IncludeAllLanguages
            ? query
            : new RemoteImageQuery(query.ProviderName)
            {
                ImageType = query.ImageType,
                IncludeDisabledProviders = query.IncludeDisabledProviders,
                IncludeAllLanguages = true
            };

        var images = await _inner.GetAvailableRemoteImages(item, effectiveQuery, cancellationToken).ConfigureAwait(false);
        var originalLanguage = _getOriginalLanguage(item);
        var preferredLanguage = _getPreferredLanguage(item);

        _logger.LogDebug(
            "Applying image language rule for item {ItemName} ({ItemId}) in library {LibraryName} ({LibraryId}); includeAllLanguages={IncludeAll}, original={Original}, preferred={Preferred}",
            item.Name,
            item.Id,
            rule!.LibraryName,
            rule.LibraryId,
            query.IncludeAllLanguages,
            originalLanguage,
            preferredLanguage);

        return ImageLanguageRanker.Apply(images, rule, originalLanguage, preferredLanguage, query.IncludeAllLanguages);
    }

    public IEnumerable<ImageProviderInfo> GetRemoteImageProviderInfo(BaseItem item)
        => _inner.GetRemoteImageProviderInfo(item);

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
