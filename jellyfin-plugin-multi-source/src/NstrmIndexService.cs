using System.Collections.Immutable;
using System.Threading.Channels;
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
    private sealed record Snapshot(
        ImmutableDictionary<string, DirectoryIndex> Directories,
        ImmutableDictionary<Guid, string> Paths,
        ImmutableDictionary<Guid, IReadOnlyList<MirrorSourceEntry>> Versions,
        ImmutableDictionary<string, MirrorSourceEntry> Sources)
    {
        public static Snapshot Empty { get; } = new(
            ImmutableDictionary<string, DirectoryIndex>.Empty,
            ImmutableDictionary<Guid, string>.Empty,
            ImmutableDictionary<Guid, IReadOnlyList<MirrorSourceEntry>>.Empty,
            ImmutableDictionary.Create<string, MirrorSourceEntry>(StringComparer.OrdinalIgnoreCase));

        public Snapshot Apply(Dictionary<string, DirectoryIndex?> changes)
        {
            var dirs = Directories.ToBuilder();
            var paths = Paths.ToBuilder();
            var versions = Versions.ToBuilder();
            var sources = Sources.ToBuilder();
            // Remove all old owners first, including both sides of moves.
            foreach (var dir in changes.Keys)
            {
                if (!dirs.TryGetValue(dir, out var old)) continue;
                dirs.Remove(dir);
                foreach (var video in old.Videos) paths.Remove(video.Id);
                foreach (var entry in old.Mirrors)
                {
                    versions.Remove(entry.OwnerVersionId);
                    sources.Remove(entry.SourceId);
                }
            }

            foreach (var (dir, row) in changes)
            {
                if (row is null) continue;
                dirs[dir] = row;
                foreach (var video in row.Videos) paths[video.Id] = video.Path;
                foreach (var group in row.Mirrors.GroupBy(e => e.OwnerVersionId))
                {
                    versions[group.Key] = group.OrderBy(e => e.Priority)
                        .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
                    foreach (var entry in group) sources[entry.SourceId] = entry;
                }
            }

            return new(dirs.ToImmutable(), paths.ToImmutable(), versions.ToImmutable(), sources.ToImmutable());
        }
    }

    private volatile Snapshot _snapshot = Snapshot.Empty;
    private readonly NstrmIndexStore _store;
    private readonly ILibraryManager _library;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<NstrmIndexService> _logger;
    private readonly string _cacheFilePath;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    private volatile bool _isScanning;
    private DateTime? _lastScanUtc;
    private ScanSummaryDto? _lastScanSummary;

    public NstrmIndexService(
        ILibraryManager library,
        IApplicationPaths applicationPaths,
        IServiceProvider serviceProvider,
        ILogger<NstrmIndexService> logger)
        : this(library, applicationPaths.DataPath, serviceProvider, logger)
    {
    }

    internal NstrmIndexService(ILibraryManager library, string dataPath, IServiceProvider serviceProvider,
        ILogger<NstrmIndexService> logger)
    {
        _library = library;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _store = new(dataPath);
        _cacheFilePath = Path.Combine(dataPath, "multi-source", "index.json");
    }

    internal bool Load()
    {
        var (rows, lastScan) = _store.Load();
        _lastScanUtc = lastScan;
        if (lastScan is null && File.Exists(_cacheFilePath))
        {
            // Serve legacy mirrors while the first complete inventory is built.
            try
            {
                using var stream = File.OpenRead(_cacheFilePath);
                var legacy = JsonSerializer.Deserialize<PersistedIndexState>(stream);
                if (legacy is not null)
                {
                    foreach (var group in legacy.Entries.GroupBy(e => GetDirectorySafe(e.FilePath)))
                    {
                        if (!string.IsNullOrEmpty(group.Key))
                            rows.TryAdd(group.Key, new(default, default, [], group.ToList()));
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "MultiSource 无法加载旧版缓存");
            }
        }

        _snapshot = Snapshot.Empty.Apply(rows.ToDictionary(p => p.Key, p => (DirectoryIndex?)p.Value));
        return lastScan is null || rows.Values.Any(row => row.Issues is null);
    }

    private void Publish(Dictionary<string, DirectoryIndex?> changes, DateTime? fullScan, CancellationToken token)
    {
        var next = (fullScan.HasValue ? Snapshot.Empty : _snapshot).Apply(changes);
        _store.Save(changes, fullScan, token);
        _snapshot = next;
    }

    private Dictionary<string, List<VideoFileDescriptor>> ReadInventory(IProgress<double>? progress, CancellationToken cancellationToken)
    {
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

                list.Add(new VideoFileDescriptor(video.Id, video.Path, video.Name ?? Path.GetFileName(video.Path), video.GetType().Name));
            }

            offset += page.Items.Count;
            if (page.Items.Count < query.Limit)
            {
                break;
            }

            progress?.Report(50d * offset / Math.Max(offset, total));
        }

        return videosByDir;
    }

    public async Task<ScanSummaryDto> ScanAllAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        _isScanning = true;
        try
        {
            var config = Plugin.Settings;
            var extensions = NstrmParser.ParseExtensions(config.Extensions);
            var videosByDir = ReadInventory(progress, cancellationToken);
            var videoCount = videosByDir.Values.Sum(v => v.Count);

            var changes = new Dictionary<string, DirectoryIndex?>(StringComparer.Ordinal);
            var errors = 0;
            var dirsProcessed = 0;
            var totalDirs = Math.Max(1, videosByDir.Count);
            foreach (var (dir, videos) in videosByDir)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    changes[dir] = ScanDirectory(dir, videos, extensions, config);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                    changes[dir] = RetainKnownMirrors(dir, videos, ex);
                    _logger.LogWarning(ex, "MultiSource 扫描目录失败: {Directory}", dir);
                }

                dirsProcessed++;
                progress?.Report(50d + (50d * dirsProcessed / totalDirs));
            }

            var nowUtc = DateTime.UtcNow;
            Publish(changes, nowUtc, cancellationToken);
            var summary = new ScanSummaryDto
            {
                DirectoriesScanned = dirsProcessed,
                VideosIndexed = videoCount,
                MirrorsIndexed = CountFiles(_snapshot),
                Errors = errors,
                CompletedAtUtc = nowUtc
            };
            _lastScanUtc = nowUtc;
            _lastScanSummary = summary;

            progress?.Report(100);
            return summary;
        }
        finally
        {
            _isScanning = false;
            _scanLock.Release();
        }
    }

    private DirectoryIndex RetainKnownMirrors(string dir, List<VideoFileDescriptor> videos, Exception error)
    {
        var ids = videos.Select(v => v.Id).ToHashSet();
        var mirrors = _snapshot.Directories.TryGetValue(dir, out var old)
            ? old.Mirrors.Where(m => ids.Contains(m.OwnerVersionId)).ToArray() : [];
        var now = DateTime.UtcNow;
        var issues = videos.Select(v => new IndexIssue("DirectoryError", dir, error.GetType().Name,
            now, v.Id, v.Name, v.Type)).ToArray();
        return new(default, now, videos, mirrors, Issues: issues);
    }

    internal async Task UpdateAsync(IReadOnlyDictionary<Guid, VideoFileDescriptor?> updates, CancellationToken token,
        IProgress<double>? postScanProgress = null,
        Dictionary<string, List<VideoFileDescriptor>>? inventory = null)
    {
        await _scanLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var config = Plugin.Settings;
            var extensions = NstrmParser.ParseExtensions(config.Extensions);
            var affected = new Dictionary<string, List<VideoFileDescriptor>>(StringComparer.Ordinal);
            List<VideoFileDescriptor> GetVideos(string dir)
            {
                if (!affected.TryGetValue(dir, out var videos))
                {
                    videos = _snapshot.Directories.TryGetValue(dir, out var old)
                        ? old.Videos.Where(v => !updates.ContainsKey(v.Id)).ToList() : [];
                    affected.Add(dir, videos);
                }

                return videos;
            }

            foreach (var (id, video) in updates)
            {
                if (_snapshot.Paths.TryGetValue(id, out var path) && GetDirectorySafe(path) is { } previous)
                    GetVideos(previous);
                if (video is not null && GetDirectorySafe(video.Path) is { Length: > 0 } current)
                    GetVideos(current).Add(video);
            }

            // Jellyfin may ignore sidecar-only changes. Check timestamps only after library scans.
            if (postScanProgress is not null)
            {
                // Refresh ownership even when a removal event was lost or the directory timestamp was preserved.
                inventory ??= ReadInventory(null, token);
                foreach (var (dir, videos) in inventory)
                {
                    if (!_snapshot.Directories.ContainsKey(dir)) affected[dir] = videos;
                }

                var checkedCount = 0;
                foreach (var (dir, row) in _snapshot.Directories)
                {
                    token.ThrowIfCancellationRequested();
                    var current = inventory.GetValueOrDefault(dir) ?? [];
                    try
                    {
                        if (current.Count == 0 || current.Count != row.Videos.Count ||
                            !current.ToHashSet().SetEquals(row.Videos) ||
                            row.MissingVideos > 0 || row.UnindexedMirrors > 0 || row.ModifiedUtc == default ||
                            current.Any(v => v.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && !File.Exists(v.Path)) ||
                            Directory.GetLastWriteTimeUtc(dir) != row.ModifiedUtc ||
                            row.Mirrors.Any(m => !File.Exists(m.FilePath) || File.GetLastWriteTimeUtc(m.FilePath) > row.ScannedUtc))
                        {
                            affected[dir] = current;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "MultiSource 检查目录失败: {Directory}", dir);
                    }

                    postScanProgress.Report(50d * ++checkedCount / _snapshot.Directories.Count);
                }
            }

            var changes = new Dictionary<string, DirectoryIndex?>(StringComparer.Ordinal);
            foreach (var (dir, videos) in affected)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    changes[dir] = videos.Count == 0 ? null : ScanDirectory(dir, videos, extensions, config);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    changes[dir] = RetainKnownMirrors(dir, videos, ex);
                    _logger.LogWarning(ex, "MultiSource 增量扫描失败: {Directory}", dir);
                }
            }

            if (changes.Count > 0) Publish(changes, null, token);
            postScanProgress?.Report(100);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private static DirectoryIndex ScanDirectory(
        string dir, IReadOnlyList<VideoFileDescriptor> videos,
        IReadOnlyList<string> extensions, Configuration config)
    {
        var started = DateTime.UtcNow;
        var mtimeUtc = Directory.GetLastWriteTimeUtc(dir);
        var mirrorFiles = new List<string>();
        var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            files.Add(file);
            if (NstrmParser.IsMatchingExtension(file, extensions, out _))
            {
                mirrorFiles.Add(file);
            }
        }

        // Keep the inventory for recovery when a missing file reappears, but never let it win a prefix match.
        var issues = new List<IndexIssue>();
        var present = new List<VideoFileDescriptor>();
        foreach (var video in videos)
        {
            if (files.Contains(video.Path) || Directory.Exists(video.Path)) present.Add(video);
            else issues.Add(new("MissingVideo", video.Path, Plugin.T("File not found in directory", "目录中没有该文件"), started, video.Id, video.Name, video.Type));
        }

        var mirrors = NstrmParser.MatchDirectoryMirrors(present, mirrorFiles, extensions, config,
            report: (path, reason) => issues.Add(new("UnindexedMirror", path, reason, started)));
        foreach (var group in present.GroupBy(v => v.Path, files.Comparer).Where(g => g.Count() > 1))
        {
            foreach (var video in group)
                issues.Add(new("DuplicatePath", group.Key, Plugin.T("Multiple items share this path", "多个条目共享路径"), started, video.Id, video.Name,
                    video.Type, mirrors.Count(m => m.OwnerVersionId == video.Id)));
        }

        return new(mtimeUtc, started, videos, mirrors, videos.Count - present.Count,
            issues.Count(i => i.Kind == "UnindexedMirror"), issues);
    }

    public IReadOnlyList<MirrorSourceEntry> GetMirrorsForVersion(Guid versionId)
        => _snapshot.Versions.TryGetValue(versionId, out var list) ? list : [];

    public bool TryGetMirrorBySourceId(string sourceId, out MirrorSourceEntry entry)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            entry = null!;
            return false;
        }

        var normalized = sourceId.Replace("-", "", StringComparison.Ordinal);
        return _snapshot.Sources.TryGetValue(normalized, out entry!)
            || _snapshot.Sources.TryGetValue(sourceId, out entry!);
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
        var snapshot = _snapshot;
        if (!snapshot.Versions.TryGetValue(versionId, out var mirrors))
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

        snapshot.Paths.TryGetValue(versionId, out var path);
        var (primaryKey, _, primaryPriority) = NstrmParser.ResolvePrimaryLabel(path, config);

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

    public IReadOnlyList<IndexIssue> GetIssues() => _snapshot.Directories.Values
        .SelectMany(row => row.Issues ?? []).OrderBy(i => i.Kind).ThenBy(i => i.Path).ThenBy(i => i.ItemId).ToArray();

    private static int CountFiles(Snapshot snapshot) => snapshot.Directories.Values.Sum(row =>
        row.Mirrors.Select(m => m.FilePath).Distinct(StringComparer.Ordinal).Count());

    public AdminStatusDto GetStatus() => new()
    {
        Enabled = Plugin.Settings.Enabled,
        IsScanning = _isScanning,
        VersionsWithMirrors = _snapshot.Versions.Count,
        TotalMirrors = CountFiles(_snapshot),
        DuplicatePaths = _snapshot.Directories.Values.SelectMany(row => row.Issues ?? [])
            .Where(i => i.Kind == "DuplicatePath").Select(i => i.Path).Distinct().Count(),
        FailedDirectories = _snapshot.Directories.Values.Count(row => row.Issues?.Any(i => i.Kind == "DirectoryError") == true),
        MissingVideos = _snapshot.Directories.Values.Sum(row => row.MissingVideos),
        UnindexedMirrors = _snapshot.Directories.Values.Sum(row => row.UnindexedMirrors),
        TrackedDirectories = _snapshot.Directories.Count,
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
    ILogger<NstrmIndexHostedService> logger) : BackgroundService
{
    private readonly Channel<(Guid Id, VideoFileDescriptor? Video)> _events =
        Channel.CreateUnbounded<(Guid, VideoFileDescriptor?)>(new() { SingleReader = true });
    private bool _bootstrap;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _bootstrap = index.Load();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "MultiSource 索引加载失败，请检查数据库并重新扫描");
        }
        library.ItemAdded += OnItemChanged;
        library.ItemUpdated += OnItemChanged;
        library.ItemRemoved += OnItemRemoved;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnItemChanged;
        library.ItemUpdated -= OnItemChanged;
        library.ItemRemoved -= OnItemRemoved;
        _events.Writer.TryComplete();
        return DrainAsync(cancellationToken);
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (ExecuteTask is not null) await ExecuteTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (Plugin.Settings.Enabled && e.Item is Video video && !string.IsNullOrWhiteSpace(video.Path))
            _events.Writer.TryWrite((video.Id, new(video.Id, video.Path, video.Name ?? Path.GetFileName(video.Path), video.GetType().Name)));
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (Plugin.Settings.Enabled && e.Item is Video video)
            _events.Writer.TryWrite((video.Id, null));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_bootstrap && Plugin.Settings.Enabled)
        {
            try
            {
                await index.ScanAllAsync(cancellationToken: stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "MultiSource 首次索引失败，请手动执行全量扫描");
            }
        }

        while (await _events.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
        {
            await Task.Delay(300, stoppingToken).ConfigureAwait(false);
            var updates = new Dictionary<Guid, VideoFileDescriptor?>();
            while (_events.Reader.TryRead(out var change)) updates[change.Id] = change.Video;
            try
            {
                await index.UpdateAsync(updates, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "MultiSource 增量索引失败");
            }
        }
    }
}

public sealed class NstrmPostScanTask(NstrmIndexService index) : ILibraryPostScanTask
{
    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!Plugin.Settings.Enabled) return Task.CompletedTask;
        if (index.GetStatus().LastScanUtc is null) return index.ScanAllAsync(progress, cancellationToken);
        return index.UpdateAsync(ImmutableDictionary<Guid, VideoFileDescriptor?>.Empty, cancellationToken, progress);
    }
}
