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
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ActiveStaleRefreshAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleStaleRefreshAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReconcileGracePeriod = TimeSpan.FromSeconds(3);

    private readonly object _folderCacheLock = new();
    private (string Path, string LibraryName)[] _virtualFolderPaths = [];
    private DateTime _virtualFolderCacheUtc = DateTime.MinValue;
    private IScheduledTaskWorker? _refreshTaskWorker;
    private DateTime? _currentTaskStartedUtc;
    private DateTime? _lastTaskCompletedUtc;
    private string? _lastResultStatus;
    private string? _lastErrorMessage;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tailer = new LogFileTailer(applicationPaths.LogDirectoryPath, store);
        tailer.Initialize();

        RefreshVirtualFolderCache();
        SubscribeEvents();
        SyncInitialTaskState();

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

                    if (_refreshTaskWorker is null)
                    {
                        TryAttachRefreshTaskWorker();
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
        var detail = reason == "无变化" ? "新增条目" : $"新增条目（{reason}）";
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
        store.RecordItemEvent("removed", id, name, path, itemType, libraryName, "条目已移除");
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
            entryDetail: "开始执行媒体库扫描任务",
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

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
    {
        var worker = args.Task;
        if (!IsRefreshLibraryTask(worker))
        {
            return;
        }

        var result = args.Result;
        _lastTaskCompletedUtc = result.EndTimeUtc;
        _lastResultStatus = result.Status.ToString();
        _lastErrorMessage = result.ErrorMessage;

        var elapsed = result.EndTimeUtc - result.StartTimeUtc;
        var statusText = result.Status switch
        {
            TaskCompletionStatus.Completed => "已完成",
            TaskCompletionStatus.Cancelled => "已取消",
            TaskCompletionStatus.Aborted => "已中止",
            TaskCompletionStatus.Failed => "失败",
            _ => result.Status.ToString()
        };

        var detail = elapsed >= TimeSpan.Zero
            ? $"扫描任务{statusText}（耗时 {elapsed.TotalSeconds:0.0}s）"
            : $"扫描任务{statusText}";
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            detail = $"{detail}：{result.ErrorMessage}";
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

    private static bool IsRefreshLibraryTask(IScheduledTaskWorker? worker) =>
        worker is not null &&
        string.Equals(worker.ScheduledTask.Key, RefreshLibraryKey, StringComparison.OrdinalIgnoreCase);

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
