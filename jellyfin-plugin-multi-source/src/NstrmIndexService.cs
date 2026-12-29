using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MultiSource;

public sealed class NstrmIndexService
{
    private static readonly TimeSpan DirCheckCooldown = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILibraryManager _library;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<NstrmIndexService> _logger;
    private readonly string _cacheFilePath;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    private readonly ConcurrentDictionary<Guid, IReadOnlyList<MirrorSourceEntry>> _byVersionId = new();
    private readonly ConcurrentDictionary<string, MirrorSourceEntry> _bySourceId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _dirMtimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _dirLastCheckedUtc = new(StringComparer.Ordinal);

    private volatile bool _isScanning;
    private DateTime? _lastScanUtc;
    private ScanSummaryDto? _lastScanSummary;

    public NstrmIndexService(
        ILibraryManager library,
        IApplicationPaths applicationPaths,
        IServiceProvider serviceProvider,
        ILogger<NstrmIndexService> logger)
    {
        _library = library;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _cacheFilePath = Path.Combine(applicationPaths.DataPath, "multi-source", "index.json");
    }

    public async Task LoadFromDiskAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_cacheFilePath))
        {
            return;
        }

        try
        {
            await using var stream = File.OpenRead(_cacheFilePath);
            var state = await JsonSerializer.DeserializeAsync<PersistedIndexState>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (state is null)
            {
                return;
            }

            _byVersionId.Clear();
            _bySourceId.Clear();

            foreach (var group in state.Entries.GroupBy(e => e.OwnerVersionId))
            {
                var ordered = group.OrderBy(e => e.Priority).ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
                _byVersionId[group.Key] = ordered;
                foreach (var entry in ordered)
                {
                    if (!string.IsNullOrEmpty(entry.SourceId))
                    {
                        _bySourceId[entry.SourceId] = entry;
                    }
                }
            }

            _lastScanUtc = state.LastScanUtc;
            _logger.LogInformation("MultiSource 已从缓存加载 {Count} 条镜像源记录", _bySourceId.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MultiSource 加载索引缓存失败，将在下次扫描时重建: {Path}", _cacheFilePath);
        }
    }

    public async Task<ScanSummaryDto> ScanAllAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        _isScanning = true;
        try
        {
            var config = Plugin.Settings;
            var extensions = NstrmParser.ParseExtensions(config.Extensions);
            var videosByDir = new Dictionary<string, List<VideoFileDescriptor>>(StringComparer.Ordinal);

            var query = new InternalItemsQuery
            {
                Recursive = true,
                MediaTypes = [MediaType.Video],
                IncludeAlternateVersions = true,
                IncludeOwnedItems = true,
                GroupByPresentationUniqueKey = false,
                Limit = 256
            };

            var offset = 0;
            var total = 0;
            var videoCount = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                query.StartIndex = offset;
                var page = _library.QueryItems(query);
                if (offset == 0)
                {
                    total = page.TotalRecordCount;
                    query.EnableTotalRecordCount = false;
                }

                foreach (var item in page.Items)
                {
                    if (item is not Video video || string.IsNullOrWhiteSpace(video.Path))
                    {
                        continue;
                    }

                    var dir = GetDirectorySafe(video.Path);
                    if (string.IsNullOrEmpty(dir))
                    {
                        continue;
                    }

                    if (!videosByDir.TryGetValue(dir, out var list))
                    {
                        list = [];
                        videosByDir[dir] = list;
                    }

                    list.Add(new VideoFileDescriptor(video.Id, video.Path, video.Name ?? Path.GetFileName(video.Path)));
                    videoCount++;
                }

                offset += page.Items.Count;
                if (page.Items.Count < query.Limit)
                {
                    break;
                }

                progress?.Report(50d * offset / Math.Max(offset, total));
            }

            var newByVersion = new Dictionary<Guid, IReadOnlyList<MirrorSourceEntry>>();
            var newBySource = new Dictionary<string, MirrorSourceEntry>(StringComparer.OrdinalIgnoreCase);
            var newDirMtimes = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var errors = 0;
            var dirsProcessed = 0;
            var totalDirs = Math.Max(1, videosByDir.Count);
            var nowUtc = DateTime.UtcNow;

            foreach (var (dir, videos) in videosByDir)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var entries = ScanDirectory(dir, videos, extensions, config, out var mtimeUtc);
                    newDirMtimes[dir] = mtimeUtc;
                    foreach (var group in entries.GroupBy(e => e.OwnerVersionId))
                    {
                        var ordered = group.OrderBy(e => e.Priority).ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
                        newByVersion[group.Key] = ordered;
                        foreach (var entry in ordered)
                        {
                            newBySource[entry.SourceId] = entry;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                    _logger.LogWarning(ex, "MultiSource 扫描目录失败: {Directory}", dir);
                }

                dirsProcessed++;
                progress?.Report(50d + (50d * dirsProcessed / totalDirs));
            }

            _byVersionId.Clear();
            foreach (var (k, v) in newByVersion)
            {
                _byVersionId[k] = v;
            }

            _bySourceId.Clear();
            foreach (var (k, v) in newBySource)
            {
                _bySourceId[k] = v;
            }

            _dirMtimes.Clear();
            _dirLastCheckedUtc.Clear();
            foreach (var (k, v) in newDirMtimes)
            {
                _dirMtimes[k] = v;
                _dirLastCheckedUtc[k] = nowUtc;
            }

            var summary = new ScanSummaryDto
            {
                DirectoriesScanned = dirsProcessed,
                VideosIndexed = videoCount,
                MirrorsIndexed = newBySource.Count,
                Errors = errors,
                CompletedAtUtc = nowUtc
            };
            _lastScanUtc = nowUtc;
            _lastScanSummary = summary;

            await SaveToDiskAsync(newBySource.Values.ToList(), nowUtc, cancellationToken).ConfigureAwait(false);
            progress?.Report(100);
            return summary;
        }
        finally
        {
            _isScanning = false;
            _scanLock.Release();
        }
    }

    public void RefreshDirectoryIfStale(BaseItem item, Configuration config)
    {
        if (string.IsNullOrWhiteSpace(item.Path))
        {
            return;
        }

        var dir = GetDirectorySafe(item.Path);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        var nowUtc = DateTime.UtcNow;
        if (_dirLastCheckedUtc.TryGetValue(dir, out var lastChecked) && nowUtc - lastChecked < DirCheckCooldown)
        {
            return;
        }

        _dirLastCheckedUtc[dir] = nowUtc;
        DateTime currentMtime;
        try
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            currentMtime = Directory.GetLastWriteTimeUtc(dir);
        }
        catch
        {
            return;
        }

        if (_dirMtimes.TryGetValue(dir, out var knownMtime) && currentMtime == knownMtime)
        {
            return;
        }

        RefreshDirectory(dir, config);
    }

    public void RefreshDirectoryForItem(BaseItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Path))
        {
            return;
        }

        var dir = GetDirectorySafe(item.Path);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        RefreshDirectory(dir, Plugin.Settings);
    }

    private void RefreshDirectory(string dir, Configuration config)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            var extensions = NstrmParser.ParseExtensions(config.Extensions);
            var videos = CollectVideosInDirectory(dir);
            var entries = ScanDirectory(dir, videos, extensions, config, out var mtimeUtc);
            var byVersion = entries
                .GroupBy(e => e.OwnerVersionId)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<MirrorSourceEntry>)g.OrderBy(e => e.Priority).ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).ToList());

            foreach (var video in videos)
            {
                if (_byVersionId.TryRemove(video.Id, out var oldEntries))
                {
                    foreach (var old in oldEntries)
                    {
                        _bySourceId.TryRemove(old.SourceId, out _);
                    }
                }

                if (byVersion.TryGetValue(video.Id, out var fresh))
                {
                    _byVersionId[video.Id] = fresh;
                    foreach (var entry in fresh)
                    {
                        _bySourceId[entry.SourceId] = entry;
                    }
                }
            }

            _dirMtimes[dir] = mtimeUtc;
            _dirLastCheckedUtc[dir] = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MultiSource 单目录刷新失败: {Directory}", dir);
        }
    }

    private List<VideoFileDescriptor> CollectVideosInDirectory(string dir)
    {
        var result = new List<VideoFileDescriptor>();
        var query = new InternalItemsQuery
        {
            Recursive = true,
            MediaTypes = [MediaType.Video],
            IncludeAlternateVersions = true,
            IncludeOwnedItems = true,
            GroupByPresentationUniqueKey = false
        };

        var items = _library.GetItemList(query);
        foreach (var item in items)
        {
            if (item is not Video video || string.IsNullOrWhiteSpace(video.Path))
            {
                continue;
            }

            var itemDir = GetDirectorySafe(video.Path);
            if (dir.Equals(itemDir, StringComparison.Ordinal))
            {
                result.Add(new VideoFileDescriptor(video.Id, video.Path, video.Name ?? Path.GetFileName(video.Path)));
            }
        }

        return result;
    }

    private static IReadOnlyList<MirrorSourceEntry> ScanDirectory(
        string dir,
        IReadOnlyList<VideoFileDescriptor> videos,
        IReadOnlyList<string> extensions,
        Configuration config,
        out DateTime mtimeUtc)
    {
        mtimeUtc = Directory.GetLastWriteTimeUtc(dir);
        if (videos.Count == 0)
        {
            return [];
        }

        var mirrorFiles = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            if (NstrmParser.IsMatchingExtension(file, extensions, out _))
            {
                mirrorFiles.Add(file);
            }
        }

        if (mirrorFiles.Count == 0)
        {
            return [];
        }

        return NstrmParser.MatchDirectoryMirrors(videos, mirrorFiles, extensions, config);
    }

    public IReadOnlyList<MirrorSourceEntry> GetMirrorsForVersion(Guid versionId)
        => _byVersionId.TryGetValue(versionId, out var list) ? list : [];

    public bool TryGetMirrorBySourceId(string sourceId, out MirrorSourceEntry entry)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            entry = null!;
            return false;
        }

        var normalized = sourceId.Replace("-", "", StringComparison.Ordinal);
        return _bySourceId.TryGetValue(normalized, out entry!)
            || _bySourceId.TryGetValue(sourceId, out entry!);
    }

    public ItemSourcesResponse GetItemSources(BaseItem item, IPAddress? clientIp, Configuration config)
    {
        var response = new ItemSourcesResponse
        {
            ItemId = item.Id.ToString("N"),
            RememberWebSelection = config.RememberWebSelection
        };

        var versionItems = CollectVersionItems(item);
        foreach (var version in versionItems)
        {
            RefreshDirectoryIfStale(version, config);
            var (primaryKey, primaryLabel, primaryPriority) = NstrmParser.ResolvePrimaryLabel(version.Path, config);
            var mirrors = GetMirrorsForVersion(version.Id);

            var options = new List<SourceOptionDto>(1 + mirrors.Count)
            {
                new()
                {
                    Id = "primary",
                    Key = primaryKey,
                    Label = primaryLabel,
                    IsPrimary = true,
                    IsRemote = version.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true,
                    Protocol = version.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true ? "Http" : "File",
                    Priority = primaryPriority
                }
            };

            foreach (var mirror in mirrors)
            {
                options.Add(new SourceOptionDto
                {
                    Id = mirror.SourceId,
                    Key = mirror.SourceKey,
                    Label = mirror.DisplayName,
                    IsPrimary = false,
                    IsRemote = mirror.IsRemote,
                    Protocol = mirror.Protocol.ToString(),
                    Priority = mirror.Priority
                });
            }

            var usePrimaryFirst = config.DefaultMode == DefaultSourceMode.PrimaryOnly
                || (config.DefaultMode == DefaultSourceMode.LanPrimaryWanPriority && NstrmParser.IsPrivateOrLocalIp(clientIp));

            List<SourceOptionDto> ordered = usePrimaryFirst
                ? [options[0], .. options.Skip(1).OrderBy(o => o.Priority).ThenBy(o => o.Label, StringComparer.OrdinalIgnoreCase)]
                : [.. options.OrderBy(o => o.Priority).ThenByDescending(o => o.IsPrimary).ThenBy(o => o.Label, StringComparer.OrdinalIgnoreCase)];

            var versionKey = version.Id.ToString("N");
            response.Versions[versionKey] = ordered;
            response.DefaultSourceIds[versionKey] = ordered[0].Id;
        }

        return response;
    }

    public MirrorSourceEntry? ResolvePlaybackTarget(
        Guid versionId,
        string? explicitSourceId,
        string? explicitSourceKey,
        IPAddress? clientIp,
        Configuration config)
    {
        var versionItem = _library.GetItemById(versionId);
        if (versionItem is Video)
        {
            RefreshDirectoryIfStale(versionItem, config);
        }

        var mirrors = GetMirrorsForVersion(versionId);
        if (mirrors.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(explicitSourceId))
        {
            if (explicitSourceId.Equals("primary", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (Guid.TryParse(explicitSourceId, out var parsedExplicit) && parsedExplicit == versionId)
            {
                return null;
            }

            var normalized = explicitSourceId.Replace("-", "", StringComparison.Ordinal);
            var match = mirrors.FirstOrDefault(m => m.SourceId.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }

            return null;
        }

        var (primaryKey, _, primaryPriority) = NstrmParser.ResolvePrimaryLabel(versionItem?.Path, config);

        if (!string.IsNullOrWhiteSpace(explicitSourceKey))
        {
            var key = NstrmParser.NormalizeSourceKey(explicitSourceKey);
            if (key.Equals("primary", StringComparison.OrdinalIgnoreCase)
                || key.Equals(primaryKey, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var byKey = mirrors.FirstOrDefault(m => m.SourceKey.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (byKey is not null)
            {
                return byKey;
            }
        }

        return ResolveDefaultMirror(mirrors, primaryPriority, clientIp, config);
    }

    internal static MirrorSourceEntry? ResolveDefaultMirror(
        IReadOnlyList<MirrorSourceEntry> mirrors,
        int primaryPriority,
        IPAddress? clientIp,
        Configuration config)
    {
        if (mirrors.Count == 0)
        {
            return null;
        }

        if (config.DefaultMode == DefaultSourceMode.PrimaryOnly)
        {
            return null;
        }

        if (config.DefaultMode == DefaultSourceMode.LanPrimaryWanPriority && NstrmParser.IsPrivateOrLocalIp(clientIp))
        {
            return null;
        }

        var bestMirror = mirrors.OrderBy(m => m.Priority).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).First();
        return bestMirror.Priority < primaryPriority ? bestMirror : null;
    }

    public AdminStatusDto GetStatus() => new()
    {
        Enabled = Plugin.Settings.Enabled,
        IsScanning = _isScanning,
        VersionsWithMirrors = _byVersionId.Count,
        TotalMirrors = _bySourceId.Count,
        TrackedDirectories = _dirMtimes.Count,
        LastScanUtc = _lastScanUtc,
        LastScanSummary = _lastScanSummary
    };

    private List<Video> CollectVersionItems(BaseItem item)
    {
        var result = new List<Video>();
        var seen = new HashSet<Guid>();

        void AddIfVideo(BaseItem? candidate)
        {
            if (candidate is Video video && seen.Add(video.Id))
            {
                result.Add(video);
            }
        }

        AddIfVideo(item);

        var mediaSourceManager = _serviceProvider.GetService<IMediaSourceManager>();
        if (mediaSourceManager is not null)
        {
            var staticSources = mediaSourceManager.GetStaticMediaSources(item, enablePathSubstitution: false, user: null);
            foreach (var source in staticSources)
            {
                if (Guid.TryParse(source.Id, out var versionId))
                {
                    AddIfVideo(_library.GetItemById(versionId));
                }
            }
        }

        return result;
    }

    private async Task SaveToDiskAsync(List<MirrorSourceEntry> entries, DateTime lastScanUtc, CancellationToken cancellationToken)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var state = new PersistedIndexState
            {
                LastScanUtc = lastScanUtc,
                Entries = entries
            };

            var tempPath = _cacheFilePath + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _cacheFilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MultiSource 写入索引缓存失败: {Path}", _cacheFilePath);
        }
    }

    private static string? GetDirectorySafe(string filePath)
    {
        try
        {
            return Path.GetDirectoryName(filePath);
        }
        catch
        {
            return null;
        }
    }
}

public sealed class NstrmIndexHostedService(
    NstrmIndexService index,
    ILibraryManager library,
    ILogger<NstrmIndexHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await index.LoadFromDiskAsync(cancellationToken).ConfigureAwait(false);
        library.ItemAdded += OnItemChanged;
        library.ItemUpdated += OnItemChanged;
        library.ItemRemoved += OnItemChanged;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnItemChanged;
        library.ItemUpdated -= OnItemChanged;
        library.ItemRemoved -= OnItemChanged;
        return Task.CompletedTask;
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (!Plugin.Settings.Enabled || e.Item is not Video video)
        {
            return;
        }

        try
        {
            index.RefreshDirectoryForItem(video);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MultiSource 处理媒体库事件失败: {Path}", video.Path);
        }
    }
}
