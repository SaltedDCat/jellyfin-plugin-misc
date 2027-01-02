using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.ScanMonitor;

public sealed class ScanStateStore
{
    private const int SubscriberQueueCapacity = 256;
    private static readonly TimeSpan LogDedupWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StateBroadcastThrottle = TimeSpan.FromMilliseconds(200);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string TrickplayManagerCategory = "Jellyfin.Server.Implementations.Trickplay.TrickplayManager";
    private const string TrickplayCategoryPrefix = "Jellyfin.Server.Implementations.Trickplay.";
    private const string RefreshTrickplayKey = "RefreshTrickplayImages";

    private readonly Lock _gate = new();
    private readonly int? _maxEntriesOverride;
    private readonly LinkedList<ScanEntry> _entries = new();
    private readonly Dictionary<Guid, ActiveRefreshInfo> _activeRefreshes = new();
    private readonly Dictionary<string, ActiveRefreshInfo> _activeTrickplay = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Level, string Category, string Message), DateTime> _recentLogs = new();
    private readonly Dictionary<(string EventType, string Path, int? Width), DateTime> _recentTrickplayEvents = new();
    private readonly ConcurrentDictionary<Guid, Channel<SseMessage>> _subscribers = new();
    private Func<Guid?, string, (Guid Id, string Name, string Path, string ItemType, string LibraryName)>? _itemResolver;

    private long _seq;
    private long _added;
    private long _updated;
    private long _removed;
    private long _refreshStarted;
    private long _refreshCompleted;
    private long _trickplayStarted;
    private long _trickplayCompleted;
    private long _warnings;
    private long _errors;
    private DateTime _lastStateBroadcastUtc = DateTime.MinValue;
    private TaskStatusSnapshot _taskStatus = new(
        IsScanRunning: false,
        TaskName: null,
        TaskKey: null,
        State: "Idle",
        Progress: null,
        StartedUtc: null,
        LastCompletedUtc: null,
        LastResultStatus: null,
        LastErrorMessage: null);
    private TaskStatusSnapshot _trickplayTaskStatus = new(
        IsScanRunning: false,
        TaskName: null,
        TaskKey: RefreshTrickplayKey,
        State: "Idle",
        Progress: null,
        StartedUtc: null,
        LastCompletedUtc: null,
        LastResultStatus: null,
        LastErrorMessage: null);

    public ScanStateStore() : this(null)
    {
    }

    internal ScanStateStore(int? maxEntriesOverride)
    {
        _maxEntriesOverride = maxEntriesOverride;
    }

    internal void SetItemResolver(
        Func<Guid?, string, (Guid Id, string Name, string Path, string ItemType, string LibraryName)>? resolver)
    {
        lock (_gate)
        {
            _itemResolver = resolver;
        }
    }

    public bool HasActiveWork
    {
        get
        {
            lock (_gate)
            {
                return _taskStatus.IsScanRunning ||
                       _trickplayTaskStatus.IsScanRunning ||
                       _activeRefreshes.Count > 0 ||
                       _activeTrickplay.Count > 0;
            }
        }
    }

    internal int EffectiveMaxEntries =>
        Math.Clamp(_maxEntriesOverride ?? Plugin.Settings.MaxEntries, 100, 20000);

    internal ScanEntry RecordItemEvent(
        string kind,
        Guid itemId,
        string name,
        string path,
        string itemType,
        string libraryName,
        string detail,
        DateTime? timestampUtc = null)
    {
        ScanEntry entry;
        string? stateJson = null;
        lock (_gate)
        {
            switch (kind)
            {
                case "added":
                    _added++;
                    break;
                case "updated":
                    _updated++;
                    break;
                case "removed":
                    _removed++;
                    break;
            }

            entry = AppendEntryLocked(
                timestampUtc ?? DateTime.UtcNow,
                kind,
                name,
                path,
                itemType,
                libraryName,
                detail,
                category: null,
                itemId: itemId == Guid.Empty ? null : itemId);
            stateJson = BuildThrottledStateJsonLocked(force: false);
        }

        Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return entry;
    }

    internal ScanEntry RecordRefreshStarted(
        Guid itemId,
        string name,
        string path,
        string itemType,
        string libraryName,
        DateTime? timestampUtc = null)
    {
        var now = timestampUtc ?? DateTime.UtcNow;
        ScanEntry entry;
        string stateJson;
        lock (_gate)
        {
            _activeRefreshes[itemId] = new ActiveRefreshInfo(
                itemId,
                name,
                path,
                itemType,
                libraryName,
                Progress: 0,
                StartedUtc: now,
                UpdatedUtc: now);
            _refreshStarted++;
            entry = AppendEntryLocked(
                now,
                "refresh_started",
                name,
                path,
                itemType,
                libraryName,
                Plugin.T("Started metadata refresh", "开始刷新元数据"),
                category: null,
                itemId: itemId == Guid.Empty ? null : itemId);
            stateJson = BuildThrottledStateJsonLocked(force: true)!;
        }

        Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        Broadcast("state", stateJson);
        return entry;
    }

    internal void RecordRefreshProgress(
        Guid itemId,
        string name,
        string path,
        string itemType,
        string libraryName,
        double progress,
        DateTime? timestampUtc = null)
    {
        var now = timestampUtc ?? DateTime.UtcNow;
        var clamped = double.IsFinite(progress) ? Math.Clamp(progress, 0, 100) : 0;
        string? stateJson;
        lock (_gate)
        {
            if (!_activeRefreshes.TryGetValue(itemId, out var existing))
            {
                return;
            }

            _activeRefreshes[itemId] = existing with
            {
                Name = string.IsNullOrWhiteSpace(name) ? existing.Name : name,
                Path = string.IsNullOrWhiteSpace(path) ? existing.Path : path,
                ItemType = string.IsNullOrWhiteSpace(itemType) ? existing.ItemType : itemType,
                LibraryName = string.IsNullOrWhiteSpace(libraryName) ? existing.LibraryName : libraryName,
                Progress = clamped,
                UpdatedUtc = now
            };

            stateJson = BuildThrottledStateJsonLocked(force: false);
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }
    }

    internal ScanEntry RecordRefreshCompleted(
        Guid itemId,
        string name,
        string path,
        string itemType,
        string libraryName,
        DateTime? timestampUtc = null)
    {
        var now = timestampUtc ?? DateTime.UtcNow;
        ScanEntry entry;
        string stateJson;
        lock (_gate)
        {
            string detail = Plugin.T("Refresh completed", "刷新完成");
            if (_activeRefreshes.Remove(itemId, out var existing))
            {
                var elapsed = now - existing.StartedUtc;
                if (elapsed >= TimeSpan.Zero)
                {
                    detail = Plugin.T($"Refresh completed ({FormatDuration(elapsed)})", $"刷新完成（耗时 {FormatDuration(elapsed)}）");
                }
            }

            _refreshCompleted++;
            entry = AppendEntryLocked(
                now,
                "refresh_completed",
                name,
                path,
                itemType,
                libraryName,
                detail,
                category: null,
                itemId: itemId == Guid.Empty ? null : itemId);
            stateJson = BuildThrottledStateJsonLocked(force: true)!;
        }

        Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        Broadcast("state", stateJson);
        return entry;
    }

    internal void UpdateTaskStatus(
        TaskStatusSnapshot status,
        bool recordEntry = false,
        string? entryDetail = null,
        bool forceBroadcast = true)
    {
        ScanEntry? entry = null;
        string? stateJson;
        lock (_gate)
        {
            _taskStatus = status;
            if (recordEntry && !string.IsNullOrWhiteSpace(entryDetail))
            {
                var kind = string.Equals(status.LastResultStatus, "Failed", StringComparison.OrdinalIgnoreCase)
                    ? "error"
                    : "task";
                entry = AppendEntryLocked(
                    DateTime.UtcNow,
                    kind,
                    status.TaskName ?? Plugin.T("Library scan", "媒体库扫描"),
                    string.Empty,
                    "ScheduledTask",
                    string.Empty,
                    entryDetail,
                    category: status.TaskKey,
                    itemId: null);
            }

            stateJson = BuildThrottledStateJsonLocked(force: forceBroadcast);
        }

        if (entry is not null)
        {
            Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }
    }

    internal void UpdateTrickplayTaskStatus(
        TaskStatusSnapshot status,
        bool recordEntry = false,
        string? entryDetail = null,
        bool forceBroadcast = true)
    {
        ScanEntry? entry = null;
        string? stateJson;
        lock (_gate)
        {
            _trickplayTaskStatus = status;
            if (recordEntry && !string.IsNullOrWhiteSpace(entryDetail))
            {
                var kind = string.Equals(status.LastResultStatus, "Failed", StringComparison.OrdinalIgnoreCase)
                    ? "error"
                    : "task";
                entry = AppendEntryLocked(
                    DateTime.UtcNow,
                    kind,
                    status.TaskName ?? Plugin.T("Generate trickplay images", "生成进度条预览图"),
                    string.Empty,
                    "ScheduledTask",
                    string.Empty,
                    entryDetail,
                    category: status.TaskKey,
                    itemId: null);
            }

            stateJson = BuildThrottledStateJsonLocked(force: forceBroadcast);
        }

        if (entry is not null)
        {
            Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }
    }

    internal ScanEntry RecordTaskEntry(string taskName, string taskKey, string detail, bool isError = false)
    {
        ScanEntry entry;
        string? stateJson;
        lock (_gate)
        {
            entry = AppendEntryLocked(
                DateTime.UtcNow,
                isError ? "error" : "task",
                taskName,
                string.Empty,
                "ScheduledTask",
                string.Empty,
                detail,
                category: taskKey,
                itemId: null);
            stateJson = BuildThrottledStateJsonLocked(force: true);
        }

        Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return entry;
    }

    internal bool RecordTrickplayLog(DateTime timestampUtc, TrickplayLogEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Path) && string.IsNullOrWhiteSpace(evt.ItemName))
        {
            return false;
        }

        var path = evt.Path ?? string.Empty;
        var dedupKey = (evt.EventType, path, evt.Width);

        Func<Guid?, string, (Guid Id, string Name, string Path, string ItemType, string LibraryName)>? resolver;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            PruneRecentTrickplayEventsLocked(now);
            if (_recentTrickplayEvents.TryGetValue(dedupKey, out var lastSeen) && now - lastSeen < LogDedupWindow)
            {
                return false;
            }

            _recentTrickplayEvents[dedupKey] = now;
            resolver = _itemResolver;
        }

        var resolved = ResolveTrickplayItem(resolver, evt.ItemId, path, evt.ItemName);

        ScanEntry entry;
        string? stateJson;
        lock (_gate)
        {
            if (evt.EventType == "trickplay_started")
            {
                // TrickplayManager uses a single-slot resource pool, so any other active path already finished/failed.
                if (_activeTrickplay.Count > 0)
                {
                    List<string>? stalePaths = null;
                    foreach (var key in _activeTrickplay.Keys)
                    {
                        if (!string.Equals(key, path, StringComparison.OrdinalIgnoreCase))
                        {
                            stalePaths ??= [];
                            stalePaths.Add(key);
                        }
                    }

                    if (stalePaths is not null)
                    {
                        foreach (var stalePath in stalePaths)
                        {
                            _activeTrickplay.Remove(stalePath);
                        }
                    }
                }

                var widthLabel = evt.Width.HasValue ? $"{evt.Width.Value}px" : null;
                _activeTrickplay[path] = new ActiveRefreshInfo(
                    resolved.Id,
                    resolved.Name,
                    resolved.Path,
                    resolved.ItemType,
                    resolved.LibraryName,
                    Progress: 0,
                    StartedUtc: timestampUtc,
                    UpdatedUtc: timestampUtc,
                    Kind: "trickplay",
                    Detail: widthLabel);
                _trickplayStarted++;

                entry = AppendEntryLocked(
                    timestampUtc,
                    "trickplay_started",
                    resolved.Name,
                    resolved.Path,
                    resolved.ItemType,
                    resolved.LibraryName,
                    evt.Detail,
                    category: TrickplayManagerCategory,
                    itemId: resolved.Id == Guid.Empty ? null : resolved.Id);
                stateJson = BuildThrottledStateJsonLocked(force: true);
            }
            else if (evt.EventType == "trickplay_completed")
            {
                var detail = evt.Detail;
                var itemId = resolved.Id;
                var name = resolved.Name;
                var itemType = resolved.ItemType;
                var libraryName = resolved.LibraryName;
                var resolvedPath = resolved.Path;

                if (_activeTrickplay.Remove(path, out var existing))
                {
                    if (existing.ItemId != Guid.Empty) itemId = existing.ItemId;
                    if (!string.IsNullOrWhiteSpace(existing.Name)) name = existing.Name;
                    if (!string.IsNullOrWhiteSpace(existing.ItemType)) itemType = existing.ItemType;
                    if (!string.IsNullOrWhiteSpace(existing.LibraryName)) libraryName = existing.LibraryName;
                    if (!string.IsNullOrWhiteSpace(existing.Path)) resolvedPath = existing.Path;

                    var elapsed = timestampUtc - existing.StartedUtc;
                    var widthPart = !string.IsNullOrWhiteSpace(existing.Detail)
                        ? (Plugin.IsChinese ? $"{existing.Detail}，" : $"{existing.Detail}, ")
                        : string.Empty;
                    detail = elapsed >= TimeSpan.Zero
                        ? Plugin.T(
                            $"Trickplay generation completed ({widthPart}{FormatDuration(elapsed)})",
                            $"预览图生成完成（{widthPart}耗时 {FormatDuration(elapsed)}）")
                        : !string.IsNullOrWhiteSpace(existing.Detail)
                            ? Plugin.T($"Trickplay generation completed ({existing.Detail})", $"预览图生成完成（{existing.Detail}）")
                            : Plugin.T("Trickplay generation completed", "预览图生成完成");
                }

                _trickplayCompleted++;
                entry = AppendEntryLocked(
                    timestampUtc,
                    "trickplay_completed",
                    name,
                    resolvedPath,
                    itemType,
                    libraryName,
                    detail,
                    category: TrickplayManagerCategory,
                    itemId: itemId == Guid.Empty ? null : itemId);
                stateJson = BuildThrottledStateJsonLocked(force: true);
            }
            else
            {
                entry = AppendEntryLocked(
                    timestampUtc,
                    "trickplay_info",
                    resolved.Name,
                    resolved.Path,
                    resolved.ItemType,
                    resolved.LibraryName,
                    evt.Detail,
                    category: TrickplayManagerCategory,
                    itemId: resolved.Id == Guid.Empty ? null : resolved.Id);
                stateJson = BuildThrottledStateJsonLocked(force: false);
            }
        }

        Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return true;
    }

    internal void ClearActiveTrickplay()
    {
        string? stateJson = null;
        lock (_gate)
        {
            if (_activeTrickplay.Count == 0)
            {
                return;
            }

            _activeTrickplay.Clear();
            stateJson = BuildThrottledStateJsonLocked(force: true);
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }
    }

    internal int PruneStaleTrickplay(TimeSpan maxAge, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var removed = 0;
        string? stateJson = null;
        lock (_gate)
        {
            List<string>? stalePaths = null;
            foreach (var pair in _activeTrickplay)
            {
                if (now - pair.Value.StartedUtc > maxAge && now - pair.Value.UpdatedUtc > maxAge)
                {
                    stalePaths ??= [];
                    stalePaths.Add(pair.Key);
                }
            }

            if (stalePaths is not null)
            {
                foreach (var path in stalePaths)
                {
                    if (_activeTrickplay.Remove(path))
                    {
                        removed++;
                    }
                }

                stateJson = BuildThrottledStateJsonLocked(force: true);
            }
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return removed;
    }

    internal bool RecordLog(DateTime timestampUtc, string level, string category, string message)
    {
        var normalized = ScanLogFilter.NormalizeLevel(level);
        if (normalized.Length == 0 || string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var trimmedMessage = message.Length > 2000 ? message[..2000] + "…" : message;
        var dedupKey = (normalized, category, trimmedMessage);

        ScanEntry entry;
        string? stateJson;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            PruneRecentLogsLocked(now);
            if (_recentLogs.TryGetValue(dedupKey, out var lastSeen) && now - lastSeen < LogDedupWindow)
            {
                return false;
            }

            _recentLogs[dedupKey] = now;
            if (normalized == "error")
            {
                _errors++;
            }
            else
            {
                _warnings++;
            }

            var clearedTrickplay = false;
            if (normalized == "error" &&
                category.StartsWith(TrickplayCategoryPrefix, StringComparison.Ordinal) &&
                _activeTrickplay.Count > 0)
            {
                _activeTrickplay.Clear();
                clearedTrickplay = true;
            }

            entry = AppendEntryLocked(
                timestampUtc,
                normalized,
                ExtractShortCategory(category),
                string.Empty,
                "Log",
                string.Empty,
                trimmedMessage,
                category: category,
                itemId: null);
            stateJson = BuildThrottledStateJsonLocked(force: clearedTrickplay);
        }

        Broadcast("entry", JsonSerializer.Serialize(entry, JsonOptions));
        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return true;
    }

    internal bool RemoveActiveRefresh(Guid itemId)
    {
        string? stateJson = null;
        bool removed;
        lock (_gate)
        {
            removed = _activeRefreshes.Remove(itemId);
            if (removed)
            {
                stateJson = BuildThrottledStateJsonLocked(force: true);
            }
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return removed;
    }

    internal int ReconcileActiveRefreshes(
        Func<Guid, double?> progressLookup,
        TimeSpan gracePeriod,
        DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        List<(Guid ItemId, DateTime UpdatedUtc)>? candidates = null;
        lock (_gate)
        {
            foreach (var pair in _activeRefreshes)
            {
                if (gracePeriod <= TimeSpan.Zero || now - pair.Value.UpdatedUtc >= gracePeriod)
                {
                    candidates ??= [];
                    candidates.Add((pair.Key, pair.Value.UpdatedUtc));
                }
            }
        }

        if (candidates is null || candidates.Count == 0)
        {
            return 0;
        }

        List<(Guid ItemId, DateTime UpdatedUtc)>? toRemove = null;
        foreach (var candidate in candidates)
        {
            double? currentProgress;
            try
            {
                currentProgress = progressLookup(candidate.ItemId);
            }
            catch
            {
                continue;
            }

            if (currentProgress is null)
            {
                toRemove ??= [];
                toRemove.Add(candidate);
            }
        }

        if (toRemove is null || toRemove.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        string? stateJson = null;
        lock (_gate)
        {
            foreach (var (itemId, updatedUtc) in toRemove)
            {
                if (_activeRefreshes.TryGetValue(itemId, out var current) &&
                    current.UpdatedUtc == updatedUtc &&
                    _activeRefreshes.Remove(itemId))
                {
                    removed++;
                }
            }

            if (removed > 0)
            {
                stateJson = BuildThrottledStateJsonLocked(force: true);
            }
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return removed;
    }

    internal int PruneStaleRefreshes(TimeSpan maxAge, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var removed = 0;
        string? stateJson = null;
        lock (_gate)
        {
            List<Guid>? staleIds = null;
            foreach (var pair in _activeRefreshes)
            {
                if (now - pair.Value.StartedUtc > maxAge && now - pair.Value.UpdatedUtc > maxAge)
                {
                    staleIds ??= [];
                    staleIds.Add(pair.Key);
                }
            }

            if (staleIds is not null)
            {
                foreach (var id in staleIds)
                {
                    if (_activeRefreshes.Remove(id))
                    {
                        removed++;
                    }
                }

                stateJson = BuildThrottledStateJsonLocked(force: true);
            }
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }

        return removed;
    }

    internal TaskStatusSnapshot GetScanTask()
    {
        lock (_gate)
        {
            return _taskStatus;
        }
    }

    internal void SyncScanRunning(bool isScanRunning)
    {
        string? stateJson = null;
        lock (_gate)
        {
            if (_taskStatus.IsScanRunning == isScanRunning)
            {
                return;
            }

            _taskStatus = _taskStatus with
            {
                IsScanRunning = isScanRunning,
                State = isScanRunning ? "Running" : "Idle",
                Progress = isScanRunning ? null : _taskStatus.Progress
            };
            stateJson = BuildThrottledStateJsonLocked(force: true);
        }

        if (stateJson is not null)
        {
            Broadcast("state", stateJson);
        }
    }

    public ScanSnapshot GetSnapshot(
        string? kind = null,
        string? library = null,
        string? search = null,
        int limit = 300,
        long afterSeq = 0)
    {
        var clampedLimit = Math.Clamp(limit, 1, 2000);
        var kindFilter = kind?.Trim();
        var libFilter = library?.Trim();
        var searchFilter = search?.Trim();

        lock (_gate)
        {
            var libraries = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var active in _activeRefreshes.Values)
            {
                if (!string.IsNullOrWhiteSpace(active.LibraryName))
                {
                    libraries.Add(active.LibraryName);
                }
            }

            foreach (var active in _activeTrickplay.Values)
            {
                if (!string.IsNullOrWhiteSpace(active.LibraryName))
                {
                    libraries.Add(active.LibraryName);
                }
            }

            var filtered = new List<ScanEntry>(Math.Min(clampedLimit, _entries.Count));
            for (var node = _entries.Last; node is not null; node = node.Previous)
            {
                var entry = node.Value;
                if (!string.IsNullOrWhiteSpace(entry.LibraryName))
                {
                    libraries.Add(entry.LibraryName);
                }

                if (afterSeq > 0 && entry.Seq <= afterSeq)
                {
                    continue;
                }

                if (filtered.Count >= clampedLimit)
                {
                    continue;
                }

                if (!MatchesKind(entry.Kind, kindFilter))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(libFilter) &&
                    !string.Equals(entry.LibraryName, libFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(searchFilter) && !MatchesSearch(entry, searchFilter))
                {
                    continue;
                }

                filtered.Add(entry);
            }

            var activeList = _activeRefreshes.Values
                .Concat(_activeTrickplay.Values)
                .OrderBy(a => a.StartedUtc)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return new ScanSnapshot(
                LatestSeq: _seq,
                ServerTimeUtc: DateTime.UtcNow,
                Task: _taskStatus,
                Counters: BuildCountersLocked(),
                ActiveRefreshes: activeList,
                Entries: filtered,
                Libraries: libraries.ToArray(),
                TrickplayTask: _trickplayTaskStatus);
        }
    }

    public void Clear()
    {
        string resetJson;
        lock (_gate)
        {
            _entries.Clear();
            _recentLogs.Clear();
            _recentTrickplayEvents.Clear();
            if (!_taskStatus.IsScanRunning)
            {
                _activeRefreshes.Clear();
            }
            if (!_trickplayTaskStatus.IsScanRunning && !_taskStatus.IsScanRunning)
            {
                _activeTrickplay.Clear();
            }
            _added = 0;
            _updated = 0;
            _removed = 0;
            _refreshStarted = 0;
            _refreshCompleted = 0;
            _trickplayStarted = 0;
            _trickplayCompleted = 0;
            _warnings = 0;
            _errors = 0;
            resetJson = BuildStatePayloadJsonLocked();
        }

        Broadcast("reset", resetJson);
    }

    internal (Guid Id, ChannelReader<SseMessage> Reader) OpenSubscription()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<SseMessage>(new BoundedChannelOptions(SubscriberQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    internal void CloseSubscription(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    internal async IAsyncEnumerable<SseMessage> Subscribe([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (id, reader) = OpenSubscription();
        try
        {
            await foreach (var message in reader.ReadAllAsync(cancellationToken))
            {
                yield return message;
            }
        }
        finally
        {
            CloseSubscription(id);
        }
    }

    internal static string FormatUpdateReason(ItemUpdateType reason)
    {
        if (reason == ItemUpdateType.None)
        {
            return Plugin.T("Unchanged", "无变化");
        }

        var parts = new List<string>(4);
        foreach (var flag in Enum.GetValues<ItemUpdateType>())
        {
            if (flag == ItemUpdateType.None || !reason.HasFlag(flag))
            {
                continue;
            }

            var label = flag.ToString() switch
            {
                "MetadataDownload" => Plugin.T("Metadata download", "元数据下载"),
                "MetadataImport" => Plugin.T("Metadata import", "元数据导入"),
                "MetadataEdit" => Plugin.T("Metadata edit", "元数据编辑"),
                "ImageUpdate" => Plugin.T("Image update", "图片更新"),
                "LocalShare" => Plugin.T("Local share", "本地共享"),
                "OtherUser" => Plugin.T("User data", "用户数据"),
                "None" => null,
                var other => other
            };

            if (!string.IsNullOrEmpty(label) && !parts.Contains(label))
            {
                parts.Add(label);
            }
        }

        return parts.Count > 0 ? string.Join(" / ", parts) : reason.ToString();
    }

    private ScanEntry AppendEntryLocked(
        DateTime timestampUtc,
        string kind,
        string itemName,
        string path,
        string itemType,
        string libraryName,
        string detail,
        string? category,
        Guid? itemId)
    {
        var entry = new ScanEntry(
            Seq: ++_seq,
            TimestampUtc: timestampUtc,
            Kind: kind,
            ItemName: itemName,
            Path: path,
            ItemType: itemType,
            LibraryName: libraryName,
            Detail: detail,
            Category: category,
            ItemId: itemId);

        _entries.AddLast(entry);
        var max = EffectiveMaxEntries;
        while (_entries.Count > max)
        {
            _entries.RemoveFirst();
        }

        return entry;
    }

    private string? BuildThrottledStateJsonLocked(bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastStateBroadcastUtc < StateBroadcastThrottle)
        {
            return null;
        }

        _lastStateBroadcastUtc = now;
        return BuildStatePayloadJsonLocked();
    }

    private string BuildStatePayloadJsonLocked()
    {
        var activeList = _activeRefreshes.Values
            .Concat(_activeTrickplay.Values)
            .OrderBy(a => a.StartedUtc)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            latestSeq = _seq,
            serverTimeUtc = DateTime.UtcNow,
            task = _taskStatus,
            trickplayTask = _trickplayTaskStatus,
            counters = BuildCountersLocked(),
            activeRefreshes = activeList
        }, JsonOptions);
    }

    private ScanCounters BuildCountersLocked() => new(
        Added: _added,
        Updated: _updated,
        Removed: _removed,
        RefreshStarted: _refreshStarted,
        RefreshCompleted: _refreshCompleted,
        Warnings: _warnings,
        Errors: _errors,
        TrickplayStarted: _trickplayStarted,
        TrickplayCompleted: _trickplayCompleted);

    private void PruneRecentLogsLocked(DateTime now)
    {
        if (_recentLogs.Count < 128)
        {
            return;
        }

        List<(string, string, string)>? expired = null;
        foreach (var pair in _recentLogs)
        {
            if (now - pair.Value >= LogDedupWindow)
            {
                expired ??= [];
                expired.Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _recentLogs.Remove(key);
            }
        }
    }

    private void PruneRecentTrickplayEventsLocked(DateTime now)
    {
        if (_recentTrickplayEvents.Count < 128)
        {
            return;
        }

        List<(string, string, int?)>? expired = null;
        foreach (var pair in _recentTrickplayEvents)
        {
            if (now - pair.Value >= LogDedupWindow)
            {
                expired ??= [];
                expired.Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _recentTrickplayEvents.Remove(key);
            }
        }
    }

    private static (Guid Id, string Name, string Path, string ItemType, string LibraryName) ResolveTrickplayItem(
        Func<Guid?, string, (Guid Id, string Name, string Path, string ItemType, string LibraryName)>? resolver,
        Guid? itemId,
        string path,
        string? explicitName)
    {
        if (resolver is not null)
        {
            try
            {
                var info = resolver(itemId, path);
                var name = !string.IsNullOrWhiteSpace(explicitName) ? explicitName : info.Name;
                return (info.Id, name, string.IsNullOrWhiteSpace(info.Path) ? path : info.Path, info.ItemType, info.LibraryName);
            }
            catch
            {
            }
        }

        var fallbackName = !string.IsNullOrWhiteSpace(explicitName)
            ? explicitName
            : Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            fallbackName = path;
        }

        return (itemId ?? Guid.Empty, fallbackName, path, "Video", string.Empty);
    }

    private void Broadcast(string eventType, string dataJson)
    {
        if (_subscribers.IsEmpty)
        {
            return;
        }

        var message = new SseMessage(eventType, dataJson);
        foreach (var pair in _subscribers)
        {
            pair.Value.Writer.TryWrite(message);
        }
    }

    private static bool MatchesKind(string entryKind, string? filter)
    {
        if (string.IsNullOrEmpty(filter) || string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(filter, "issues", StringComparison.OrdinalIgnoreCase))
        {
            return entryKind is "warning" or "error";
        }

        if (string.Equals(filter, "refresh", StringComparison.OrdinalIgnoreCase))
        {
            return entryKind is "refresh_started" or "refresh_completed";
        }

        if (string.Equals(filter, "trickplay", StringComparison.OrdinalIgnoreCase))
        {
            return entryKind is "trickplay_started" or "trickplay_completed" or "trickplay_info";
        }

        return string.Equals(entryKind, filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesSearch(ScanEntry entry, string search)
    {
        return entry.ItemName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               entry.Path.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               entry.Detail.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               entry.LibraryName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               (entry.Category?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string ExtractShortCategory(string category)
    {
        var idx = category.LastIndexOf('.');
        return idx >= 0 && idx < category.Length - 1 ? category[(idx + 1)..] : category;
    }

    private static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalMinutes >= 1)
        {
            return $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:00}s";
        }

        if (elapsed.TotalSeconds >= 1)
        {
            return $"{elapsed.TotalSeconds:0.0}s";
        }

        return $"{Math.Max(0, (int)elapsed.TotalMilliseconds)}ms";
    }
}
