using Jellyfin.Data.Events;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScanMonitor;

internal sealed class ScanMonitorService(
    ILibraryManager libraryManager,
    IProviderManager providerManager,
    ITaskManager taskManager,
    IApplicationPaths applicationPaths,
    ScanStateStore store,
    ILogger<ScanMonitorService> logger) : BackgroundService
{
    private const string RefreshLibraryKey = "RefreshLibrary";
    private const string RefreshTrickplayKey = "RefreshTrickplayImages";
    private const string MoveTrickplayKey = "MoveTrickplayImages";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ActiveStaleRefreshAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleStaleRefreshAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleStaleTrickplayAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReconcileGracePeriod = TimeSpan.FromSeconds(3);

    private readonly object _folderCacheLock = new();
    private (string Path, string LibraryName)[] _virtualFolderPaths = [];
    private DateTime _virtualFolderCacheUtc = DateTime.MinValue;
    private IScheduledTaskWorker? _refreshTaskWorker;
    private DateTime? _currentTaskStartedUtc;
    private DateTime? _lastTaskCompletedUtc;
    private string? _lastResultStatus;
    private string? _lastErrorMessage;
    private IScheduledTaskWorker? _trickplayTaskWorker;
    private DateTime? _trickplayTaskStartedUtc;
    private DateTime? _lastTrickplayCompletedUtc;
    private string? _lastTrickplayResultStatus;
    private string? _lastTrickplayErrorMessage;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tailer = new LogFileTailer(applicationPaths.LogDirectoryPath, store);
        tailer.Initialize();

        RefreshVirtualFolderCache();
        store.SetItemResolver(ResolveItemByIdOrPath);
        SubscribeEvents();
        SyncInitialTaskState();
        SyncInitialTrickplayTaskState();

        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (Plugin.Settings.CaptureLogs)
                    {
                        tailer.Poll();
                    }

                    ReconcileActiveRefreshes(ReconcileGracePeriod);
                    var isScanRunning = _refreshTaskWorker is { State: TaskState.Running } || libraryManager.IsScanRunning;
                    store.PruneStaleRefreshes(isScanRunning ? ActiveStaleRefreshAge : IdleStaleRefreshAge);

                    var isTrickplayActive = _trickplayTaskWorker is { State: TaskState.Running } || isScanRunning;
                    store.PruneStaleTrickplay(isTrickplayActive ? ActiveStaleRefreshAge : IdleStaleTrickplayAge);

                    if (_refreshTaskWorker is null)
                    {
                        TryAttachRefreshTaskWorker();
                    }

                    if (_trickplayTaskWorker is null)
                    {
                        TryAttachTrickplayTaskWorker();
                    }

                    if (_refreshTaskWorker is not { State: TaskState.Running })
                    {
                        store.SyncScanRunning(libraryManager.IsScanRunning);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "ScanMonitor periodic tick failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            UnsubscribeEvents();
            store.SetItemResolver(null);
        }
    }

    private void SubscribeEvents()
    {
        libraryManager.ItemAdded += OnItemAdded;
        libraryManager.ItemUpdated += OnItemUpdated;
        libraryManager.ItemRemoved += OnItemRemoved;

        providerManager.RefreshStarted += OnRefreshStarted;
        providerManager.RefreshProgress += OnRefreshProgress;
        providerManager.RefreshCompleted += OnRefreshCompleted;

        taskManager.TaskExecuting += OnTaskExecuting;
        taskManager.TaskCompleted += OnTaskCompleted;

        TryAttachRefreshTaskWorker();
        TryAttachTrickplayTaskWorker();
    }

    private void TryAttachTrickplayTaskWorker()
    {
        var worker = taskManager.ScheduledTasks
            .FirstOrDefault(w => string.Equals(w.ScheduledTask.Key, RefreshTrickplayKey, StringComparison.OrdinalIgnoreCase));
        if (worker is null || _trickplayTaskWorker == worker)
        {
            return;
        }

        if (_trickplayTaskWorker is not null)
        {
            _trickplayTaskWorker.TaskProgress -= OnTrickplayTaskProgress;
        }

        _trickplayTaskWorker = worker;
        _trickplayTaskWorker.TaskProgress += OnTrickplayTaskProgress;
        SyncInitialTrickplayTaskState();
    }

    private void TryAttachRefreshTaskWorker()
    {
        var worker = taskManager.ScheduledTasks
            .FirstOrDefault(w => string.Equals(w.ScheduledTask.Key, RefreshLibraryKey, StringComparison.OrdinalIgnoreCase));
        if (worker is null)
        {
            return;
        }

        if (_refreshTaskWorker == worker)
        {
            return;
        }

        if (_refreshTaskWorker is not null)
        {
            _refreshTaskWorker.TaskProgress -= OnRefreshTaskProgress;
        }

        _refreshTaskWorker = worker;
        _refreshTaskWorker.TaskProgress += OnRefreshTaskProgress;
        SyncInitialTaskState();
    }

    private void UnsubscribeEvents()
    {
        libraryManager.ItemAdded -= OnItemAdded;
        libraryManager.ItemUpdated -= OnItemUpdated;
        libraryManager.ItemRemoved -= OnItemRemoved;

        providerManager.RefreshStarted -= OnRefreshStarted;
        providerManager.RefreshProgress -= OnRefreshProgress;
        providerManager.RefreshCompleted -= OnRefreshCompleted;

        taskManager.TaskExecuting -= OnTaskExecuting;
        taskManager.TaskCompleted -= OnTaskCompleted;

        if (_refreshTaskWorker is not null)
        {
            _refreshTaskWorker.TaskProgress -= OnRefreshTaskProgress;
            _refreshTaskWorker = null;
        }

        if (_trickplayTaskWorker is not null)
        {
            _trickplayTaskWorker.TaskProgress -= OnTrickplayTaskProgress;
            _trickplayTaskWorker = null;
        }
    }

    private void SyncInitialTrickplayTaskState()
    {
        var worker = _trickplayTaskWorker;
        if (worker is null)
        {
            return;
        }

        var last = worker.LastExecutionResult;
        _lastTrickplayCompletedUtc = last?.EndTimeUtc;
        _lastTrickplayResultStatus = last?.Status.ToString();
        _lastTrickplayErrorMessage = last?.ErrorMessage;

        var running = worker.State == TaskState.Running;
        if (running)
        {
            _trickplayTaskStartedUtc = DateTime.UtcNow;
        }

        store.UpdateTrickplayTaskStatus(new TaskStatusSnapshot(
            IsScanRunning: running,
            TaskName: worker.Name,
            TaskKey: worker.ScheduledTask.Key,
            State: worker.State.ToString(),
            Progress: worker.CurrentProgress,
            StartedUtc: _trickplayTaskStartedUtc,
            LastCompletedUtc: _lastTrickplayCompletedUtc,
            LastResultStatus: _lastTrickplayResultStatus,
            LastErrorMessage: _lastTrickplayErrorMessage),
            recordEntry: false,
            forceBroadcast: true);
    }

    private void SyncInitialTaskState()
    {
        var worker = _refreshTaskWorker;
        if (worker is null)
        {
            store.SyncScanRunning(libraryManager.IsScanRunning);
            return;
        }

        var last = worker.LastExecutionResult;
        _lastTaskCompletedUtc = last?.EndTimeUtc;
        _lastResultStatus = last?.Status.ToString();
        _lastErrorMessage = last?.ErrorMessage;

        var running = worker.State == TaskState.Running || libraryManager.IsScanRunning;
        if (running)
        {
            _currentTaskStartedUtc = DateTime.UtcNow;
        }

        store.UpdateTaskStatus(new TaskStatusSnapshot(
            IsScanRunning: running,
            TaskName: worker.Name,
            TaskKey: worker.ScheduledTask.Key,
            State: worker.State.ToString(),
            Progress: worker.CurrentProgress,
            StartedUtc: _currentTaskStartedUtc,
            LastCompletedUtc: _lastTaskCompletedUtc,
            LastResultStatus: _lastResultStatus,
            LastErrorMessage: _lastErrorMessage),
            recordEntry: false,
            forceBroadcast: true);
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not { } item)
        {
            return;
        }

        var (id, name, path, itemType, libraryName) = ExtractItemInfo(item);
        var reason = ScanStateStore.FormatUpdateReason(args.UpdateReason);
        var detail = args.UpdateReason == ItemUpdateType.None
            ? Plugin.T("Item added", "新增条目")
            : Plugin.T($"Item added ({reason})", $"新增条目（{reason}）");
        store.RecordItemEvent("added", id, name, path, itemType, libraryName, detail);
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not { } item)
        {
            return;
        }

        if (args.UpdateReason == ItemUpdateType.None && !Plugin.Settings.IncludeUnchanged)
        {
            return;
        }

        var (id, name, path, itemType, libraryName) = ExtractItemInfo(item);
        var detail = ScanStateStore.FormatUpdateReason(args.UpdateReason);
        store.RecordItemEvent("updated", id, name, path, itemType, libraryName, detail);
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not { } item)
        {
            return;
        }

        var (id, name, path, itemType, libraryName) = ExtractItemInfo(item);
        store.RecordItemEvent("removed", id, name, path, itemType, libraryName, Plugin.T("Item removed", "条目已移除"));
    }

    private void OnRefreshStarted(object? sender, GenericEventArgs<BaseItem> args)
    {
        if (args.Argument is not { } item)
        {
            return;
        }

        var (id, name, path, itemType, libraryName) = ExtractItemInfo(item);
        store.RecordRefreshStarted(id, name, path, itemType, libraryName);
    }

    private void OnRefreshProgress(object? sender, GenericEventArgs<Tuple<BaseItem, double>> args)
    {
        if (args.Argument?.Item1 is not { } item)
        {
            return;
        }

        var progress = args.Argument.Item2;
        var queried = providerManager.GetRefreshProgress(item.Id);
        if (!queried.HasValue)
        {
            store.RemoveActiveRefresh(item.Id);
            return;
        }

        if (progress <= 0)
        {
            progress = queried.Value;
        }

        var (id, name, path, itemType, libraryName) = ExtractItemInfo(item);
        store.RecordRefreshProgress(id, name, path, itemType, libraryName, progress);
    }

    private void OnRefreshCompleted(object? sender, GenericEventArgs<BaseItem> args)
    {
        if (args.Argument is not { } item)
        {
            return;
        }

        var (id, name, path, itemType, libraryName) = ExtractItemInfo(item);
        store.RecordRefreshCompleted(id, name, path, itemType, libraryName);
    }

    private void OnTaskExecuting(object? sender, GenericEventArgs<IScheduledTaskWorker> args)
    {
        var worker = args.Argument;
        if (IsRefreshTrickplayTask(worker))
        {
            if (_trickplayTaskWorker != worker)
            {
                if (_trickplayTaskWorker is not null)
                {
                    _trickplayTaskWorker.TaskProgress -= OnTrickplayTaskProgress;
                }

                _trickplayTaskWorker = worker;
                _trickplayTaskWorker.TaskProgress += OnTrickplayTaskProgress;
            }

            RefreshVirtualFolderCache();
            _trickplayTaskStartedUtc = DateTime.UtcNow;

            store.UpdateTrickplayTaskStatus(new TaskStatusSnapshot(
                IsScanRunning: true,
                TaskName: worker.Name,
                TaskKey: worker.ScheduledTask.Key,
                State: TaskState.Running.ToString(),
                Progress: worker.CurrentProgress ?? 0,
                StartedUtc: _trickplayTaskStartedUtc,
                LastCompletedUtc: _lastTrickplayCompletedUtc,
                LastResultStatus: _lastTrickplayResultStatus,
                LastErrorMessage: _lastTrickplayErrorMessage),
                recordEntry: true,
                entryDetail: Plugin.T("Started trickplay generation task", "开始执行预览图生成任务"),
                forceBroadcast: true);
            return;
        }

        if (IsMoveTrickplayTask(worker))
        {
            RefreshVirtualFolderCache();
            store.RecordTaskEntry(worker.Name, worker.ScheduledTask.Key, Plugin.T("Started trickplay migration task", "开始执行预览图迁移任务"));
            return;
        }

        if (!IsRefreshLibraryTask(worker))
        {
            return;
        }

        if (_refreshTaskWorker != worker)
        {
            if (_refreshTaskWorker is not null)
            {
                _refreshTaskWorker.TaskProgress -= OnRefreshTaskProgress;
            }

            _refreshTaskWorker = worker;
            _refreshTaskWorker.TaskProgress += OnRefreshTaskProgress;
        }

        RefreshVirtualFolderCache();
        _currentTaskStartedUtc = DateTime.UtcNow;

        store.UpdateTaskStatus(new TaskStatusSnapshot(
            IsScanRunning: true,
            TaskName: worker.Name,
            TaskKey: worker.ScheduledTask.Key,
            State: TaskState.Running.ToString(),
            Progress: worker.CurrentProgress ?? 0,
            StartedUtc: _currentTaskStartedUtc,
            LastCompletedUtc: _lastTaskCompletedUtc,
            LastResultStatus: _lastResultStatus,
            LastErrorMessage: _lastErrorMessage),
            recordEntry: true,
            entryDetail: Plugin.T("Started library scan task", "开始执行媒体库扫描任务"),
            forceBroadcast: true);
    }

    private void OnRefreshTaskProgress(object? sender, GenericEventArgs<double> args)
    {
        var worker = _refreshTaskWorker;
        store.UpdateTaskStatus(new TaskStatusSnapshot(
            IsScanRunning: true,
            TaskName: worker?.Name,
            TaskKey: worker?.ScheduledTask.Key ?? RefreshLibraryKey,
            State: TaskState.Running.ToString(),
            Progress: Math.Clamp(args.Argument, 0, 100),
            StartedUtc: _currentTaskStartedUtc,
            LastCompletedUtc: _lastTaskCompletedUtc,
            LastResultStatus: _lastResultStatus,
            LastErrorMessage: _lastErrorMessage),
            recordEntry: false,
            forceBroadcast: false);
    }

    private void OnTrickplayTaskProgress(object? sender, GenericEventArgs<double> args)
    {
        var worker = _trickplayTaskWorker;
        store.UpdateTrickplayTaskStatus(new TaskStatusSnapshot(
            IsScanRunning: true,
            TaskName: worker?.Name,
            TaskKey: worker?.ScheduledTask.Key ?? RefreshTrickplayKey,
            State: TaskState.Running.ToString(),
            Progress: Math.Clamp(args.Argument, 0, 100),
            StartedUtc: _trickplayTaskStartedUtc,
            LastCompletedUtc: _lastTrickplayCompletedUtc,
            LastResultStatus: _lastTrickplayResultStatus,
            LastErrorMessage: _lastTrickplayErrorMessage),
            recordEntry: false,
            forceBroadcast: false);
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
    {
        var worker = args.Task;
        if (IsRefreshTrickplayTask(worker))
        {
            var tpResult = args.Result;
            _lastTrickplayCompletedUtc = tpResult.EndTimeUtc;
            _lastTrickplayResultStatus = tpResult.Status.ToString();
            _lastTrickplayErrorMessage = tpResult.ErrorMessage;

            var tpElapsed = tpResult.EndTimeUtc - tpResult.StartTimeUtc;
            var tpStatusText = FormatTaskStatus(tpResult.Status);
            var tpDetail = tpElapsed >= TimeSpan.Zero
                ? Plugin.T(
                    $"Trickplay generation task {tpStatusText} ({tpElapsed.TotalSeconds:0.0}s)",
                    $"预览图生成任务{tpStatusText}（耗时 {tpElapsed.TotalSeconds:0.0}s）")
                : Plugin.T(
                    $"Trickplay generation task {tpStatusText}",
                    $"预览图生成任务{tpStatusText}");
            if (!string.IsNullOrWhiteSpace(tpResult.ErrorMessage))
            {
                tpDetail = Plugin.IsChinese ? $"{tpDetail}：{tpResult.ErrorMessage}" : $"{tpDetail}: {tpResult.ErrorMessage}";
            }

            _trickplayTaskStartedUtc = null;
            if (!libraryManager.IsScanRunning)
            {
                store.ClearActiveTrickplay();
            }

            store.UpdateTrickplayTaskStatus(new TaskStatusSnapshot(
                IsScanRunning: false,
                TaskName: worker.Name,
                TaskKey: worker.ScheduledTask.Key,
                State: TaskState.Idle.ToString(),
                Progress: tpResult.Status == TaskCompletionStatus.Completed ? 100 : worker.CurrentProgress,
                StartedUtc: null,
                LastCompletedUtc: _lastTrickplayCompletedUtc,
                LastResultStatus: _lastTrickplayResultStatus,
                LastErrorMessage: _lastTrickplayErrorMessage),
                recordEntry: true,
                entryDetail: tpDetail,
                forceBroadcast: true);
            return;
        }

        if (IsMoveTrickplayTask(worker))
        {
            var mvResult = args.Result;
            var mvElapsed = mvResult.EndTimeUtc - mvResult.StartTimeUtc;
            var mvStatusText = FormatTaskStatus(mvResult.Status);
            var mvDetail = mvElapsed >= TimeSpan.Zero
                ? Plugin.T(
                    $"Trickplay migration task {mvStatusText} ({mvElapsed.TotalSeconds:0.0}s)",
                    $"预览图迁移任务{mvStatusText}（耗时 {mvElapsed.TotalSeconds:0.0}s）")
                : Plugin.T(
                    $"Trickplay migration task {mvStatusText}",
                    $"预览图迁移任务{mvStatusText}");
            if (!string.IsNullOrWhiteSpace(mvResult.ErrorMessage))
            {
                mvDetail = Plugin.IsChinese ? $"{mvDetail}：{mvResult.ErrorMessage}" : $"{mvDetail}: {mvResult.ErrorMessage}";
            }

            store.RecordTaskEntry(
                worker.Name,
                worker.ScheduledTask.Key,
                mvDetail,
                isError: mvResult.Status == TaskCompletionStatus.Failed);
            return;
        }

        if (!IsRefreshLibraryTask(worker))
        {
            return;
        }

        var result = args.Result;
        _lastTaskCompletedUtc = result.EndTimeUtc;
        _lastResultStatus = result.Status.ToString();
        _lastErrorMessage = result.ErrorMessage;

        var elapsed = result.EndTimeUtc - result.StartTimeUtc;
        var statusText = FormatTaskStatus(result.Status);

        var detail = elapsed >= TimeSpan.Zero
            ? Plugin.T(
                $"Library scan task {statusText} ({elapsed.TotalSeconds:0.0}s)",
                $"扫描任务{statusText}（耗时 {elapsed.TotalSeconds:0.0}s）")
            : Plugin.T(
                $"Library scan task {statusText}",
                $"扫描任务{statusText}");
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            detail = Plugin.IsChinese ? $"{detail}：{result.ErrorMessage}" : $"{detail}: {result.ErrorMessage}";
        }

        _currentTaskStartedUtc = null;
        ReconcileActiveRefreshes(TimeSpan.Zero);
        store.UpdateTaskStatus(new TaskStatusSnapshot(
            IsScanRunning: false,
            TaskName: worker.Name,
            TaskKey: worker.ScheduledTask.Key,
            State: TaskState.Idle.ToString(),
            Progress: result.Status == TaskCompletionStatus.Completed ? 100 : worker.CurrentProgress,
            StartedUtc: null,
            LastCompletedUtc: _lastTaskCompletedUtc,
            LastResultStatus: _lastResultStatus,
            LastErrorMessage: _lastErrorMessage),
            recordEntry: true,
            entryDetail: detail,
            forceBroadcast: true);
    }

    private void ReconcileActiveRefreshes(TimeSpan gracePeriod) =>
        store.ReconcileActiveRefreshes(providerManager.GetRefreshProgress, gracePeriod);

    private static string FormatTaskStatus(TaskCompletionStatus status) => status switch
    {
        TaskCompletionStatus.Completed => Plugin.T("completed", "已完成"),
        TaskCompletionStatus.Cancelled => Plugin.T("cancelled", "已取消"),
        TaskCompletionStatus.Aborted => Plugin.T("aborted", "已中止"),
        TaskCompletionStatus.Failed => Plugin.T("failed", "失败"),
        _ => status.ToString()
    };

    private static bool IsRefreshLibraryTask(IScheduledTaskWorker? worker) =>
        worker is not null &&
        string.Equals(worker.ScheduledTask.Key, RefreshLibraryKey, StringComparison.OrdinalIgnoreCase);

    private static bool IsRefreshTrickplayTask(IScheduledTaskWorker? worker) =>
        worker is not null &&
        string.Equals(worker.ScheduledTask.Key, RefreshTrickplayKey, StringComparison.OrdinalIgnoreCase);

    private static bool IsMoveTrickplayTask(IScheduledTaskWorker? worker) =>
        worker is not null &&
        string.Equals(worker.ScheduledTask.Key, MoveTrickplayKey, StringComparison.OrdinalIgnoreCase);

    private (Guid Id, string Name, string Path, string ItemType, string LibraryName) ResolveItemByIdOrPath(Guid? itemId, string path)
    {
        try
        {
            BaseItem? item = null;
            if (itemId.HasValue && itemId.Value != Guid.Empty)
            {
                item = libraryManager.GetItemById(itemId.Value);
            }

            if (item is null && !string.IsNullOrWhiteSpace(path))
            {
                item = libraryManager.FindByPath(path, false);
            }

            if (item is not null)
            {
                return ExtractItemInfo(item);
            }
        }
        catch
        {
        }

        var fallbackName = string.IsNullOrWhiteSpace(path)
            ? "Video"
            : Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            fallbackName = path;
        }

        var libraryName = ResolveLibraryNameFromPath(path);
        return (itemId ?? Guid.Empty, fallbackName, path, "Video", libraryName);
    }

    private (Guid Id, string Name, string Path, string ItemType, string LibraryName) ExtractItemInfo(BaseItem item)
    {
        var id = item.Id;
        var itemType = item.GetType().Name;
        var name = string.IsNullOrWhiteSpace(item.Name) ? itemType : item.Name;
        var path = item.Path ?? string.Empty;
        var libraryName = ResolveLibraryName(item, path);
        return (id, name, path, itemType, libraryName);
    }

    private string ResolveLibraryName(BaseItem item, string path)
    {
        try
        {
            var topParent = item.GetTopParent();
            if (topParent is not null &&
                !string.IsNullOrWhiteSpace(topParent.Name) &&
                !string.Equals(topParent.Name, "root", StringComparison.OrdinalIgnoreCase))
            {
                return topParent.Name;
            }
        }
        catch
        {
        }

        return ResolveLibraryNameFromPath(path);
    }

    private string ResolveLibraryNameFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        (string Path, string LibraryName)[] cache;
        lock (_folderCacheLock)
        {
            cache = _virtualFolderPaths;
        }

        if (DateTime.UtcNow - _virtualFolderCacheUtc > TimeSpan.FromMinutes(5) || cache.Length == 0)
        {
            cache = RefreshVirtualFolderCache();
        }

        foreach (var (folderPath, libraryName) in cache)
        {
            if (path.StartsWith(folderPath, StringComparison.OrdinalIgnoreCase))
            {
                return libraryName;
            }
        }

        return string.Empty;
    }

    private (string Path, string LibraryName)[] RefreshVirtualFolderCache()
    {
        try
        {
            var folders = libraryManager.GetVirtualFolders();
            var list = new List<(string Path, string LibraryName)>();
            foreach (var folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder.Name) || folder.Locations is null)
                {
                    continue;
                }

                foreach (var loc in folder.Locations)
                {
                    if (!string.IsNullOrWhiteSpace(loc))
                    {
                        var normalized = loc.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        list.Add((normalized + Path.DirectorySeparatorChar, folder.Name));
                    }
                }
            }

            var sorted = list.OrderByDescending(x => x.Path.Length).ToArray();
            lock (_folderCacheLock)
            {
                _virtualFolderPaths = sorted;
                _virtualFolderCacheUtc = DateTime.UtcNow;
            }

            return sorted;
        }
        catch
        {
            return [];
        }
    }
}
