using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.ScanMonitor;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception(message);
    }
}

// 1. ScanStateStore: item events, refresh lifecycle, counters, filtering, eviction, SSE, Clear
{
    var store = new ScanStateStore(maxEntriesOverride: 100);
    var (subId, reader) = store.OpenSubscription();
    try
    {
        var itemId = Guid.NewGuid();
        var t0 = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);
        store.RecordRefreshStarted(itemId, "Inception", "/media/movies/Inception.mkv", "Movie", "Movies", t0);

        var snap1 = store.GetSnapshot();
        Assert(snap1.ActiveRefreshes.Count == 1, "Expected 1 active refresh");
        Assert(snap1.ActiveRefreshes[0].Progress == 0, "Expected 0% initial progress");
        Assert(snap1.Counters.RefreshStarted == 1, "Expected RefreshStarted=1");
        Assert(store.HasActiveWork, "Expected HasActiveWork=true during active refresh");

        store.RecordRefreshProgress(itemId, "Inception", "/media/movies/Inception.mkv", "Movie", "Movies", 62.5, t0.AddSeconds(2));
        var snap2 = store.GetSnapshot();
        Assert(Math.Abs(snap2.ActiveRefreshes[0].Progress - 62.5) < 0.01, "Expected progress updated to 62.5");

        store.RecordItemEvent("added", itemId, "Inception", "/media/movies/Inception.mkv", "Movie", "Movies", "新增条目（元数据下载）", t0.AddSeconds(3));
        store.RecordItemEvent("updated", itemId, "Inception", "/media/movies/Inception.mkv", "Movie", "Movies", ScanStateStore.FormatUpdateReason(ItemUpdateType.ImageUpdate | ItemUpdateType.MetadataDownload), t0.AddSeconds(4));
        store.RecordItemEvent("removed", Guid.NewGuid(), "OldMovie", "/media/movies/OldMovie.mkv", "Movie", "Movies", "条目已移除", t0.AddSeconds(5));
        store.RecordItemEvent("added", Guid.NewGuid(), "Pilot", "/media/shows/Pilot.mkv", "Episode", "Shows", "新增条目", t0.AddSeconds(6));

        var completed = store.RecordRefreshCompleted(itemId, "Inception", "/media/movies/Inception.mkv", "Movie", "Movies", t0.AddSeconds(8));
        Assert(completed.Detail.Contains("8.0s"), $"Expected elapsed duration in detail, got: {completed.Detail}");

        var snap3 = store.GetSnapshot();
        Assert(snap3.ActiveRefreshes.Count == 0, "Expected active refresh removed on completion");
        Assert(!store.HasActiveWork, "Expected HasActiveWork=false after completion");
        Assert(snap3.Counters.Added == 2, "Expected Added=2");
        Assert(snap3.Counters.Updated == 1, "Expected Updated=1");
        Assert(snap3.Counters.Removed == 1, "Expected Removed=1");
        Assert(snap3.Counters.RefreshCompleted == 1, "Expected RefreshCompleted=1");
        Assert(snap3.Libraries.SequenceEqual(["Movies", "Shows"]), "Expected sorted distinct libraries");

        var filteredLib = store.GetSnapshot(library: "Shows");
        Assert(filteredLib.Entries.Count == 1 && filteredLib.Entries[0].ItemName == "Pilot", "Library filter failed");

        var filteredSearch = store.GetSnapshot(search: "OldMovie");
        Assert(filteredSearch.Entries.Count == 1 && filteredSearch.Entries[0].Kind == "removed", "Search filter failed");

        var filteredKind = store.GetSnapshot(kind: "refresh");
        Assert(filteredKind.Entries.Count == 2, "Refresh kind filter failed");

        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
        var reasonEn = ScanStateStore.FormatUpdateReason(ItemUpdateType.MetadataImport | ItemUpdateType.ImageUpdate);
        Assert(reasonEn.Contains("Metadata import") && reasonEn.Contains("Image update"), $"Unexpected en-US reason text: {reasonEn}");
        Assert(ScanStateStore.FormatUpdateReason(ItemUpdateType.None) == "Unchanged", "en-US None reason label mismatch");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
        var reasonText = ScanStateStore.FormatUpdateReason(ItemUpdateType.MetadataImport | ItemUpdateType.ImageUpdate);
        Assert(reasonText.Contains("元数据导入") && reasonText.Contains("图片更新"), $"Unexpected reason text: {reasonText}");
        Assert(ScanStateStore.FormatUpdateReason(ItemUpdateType.None) == "无变化", "None reason label mismatch");
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");

        // SSE received events
        Assert(reader.TryRead(out var firstMsg) && firstMsg.EventType == "entry", "Expected SSE entry message");

        // Ring buffer eviction (limit clamped to min 100)
        for (var i = 0; i < 130; i++)
        {
            store.RecordItemEvent("added", Guid.NewGuid(), $"Item-{i}", $"/media/{i}.mkv", "Movie", "Movies", "新增条目");
        }
        var evicted = store.GetSnapshot(limit: 500);
        Assert(evicted.Entries.Count == 100, $"Expected 100 retained entries, got {evicted.Entries.Count}");
        Assert(evicted.Entries[0].ItemName == "Item-129", "Expected newest entry first");

        // Late/orphan progress must not resurrect completed or unknown items
        store.RecordRefreshProgress(itemId, "Inception", "/media/movies/Inception.mkv", "Movie", "Movies", 30, t0.AddSeconds(9));
        store.RecordRefreshProgress(Guid.NewGuid(), "Ghost", "/media/ghost.mkv", "Movie", "Movies", 50, t0.AddSeconds(10));
        Assert(store.GetSnapshot().ActiveRefreshes.Count == 0, "Expected late/orphan progress to be ignored");

        // RemoveActiveRefresh
        var removeId = Guid.NewGuid();
        store.RecordRefreshStarted(removeId, "Removable", "/media/rem.mkv", "Movie", "Movies", t0);
        Assert(store.RemoveActiveRefresh(removeId), "Expected RemoveActiveRefresh to return true for active item");
        Assert(!store.RemoveActiveRefresh(removeId), "Expected RemoveActiveRefresh to return false for absent item");
        Assert(store.GetSnapshot().ActiveRefreshes.Count == 0, "Expected active item removed by RemoveActiveRefresh");

        // ReconcileActiveRefreshes: grace period, active progress kept, null removed, concurrent restart preserved
        var youngId = Guid.NewGuid();
        var oldGoneId = Guid.NewGuid();
        var oldActiveId = Guid.NewGuid();
        var restartedId = Guid.NewGuid();
        store.RecordRefreshStarted(youngId, "Young", "/media/young.mkv", "Movie", "Movies", t0.AddSeconds(10));
        store.RecordRefreshStarted(oldGoneId, "OldGone", "/media/old-gone.mkv", "Movie", "Movies", t0);
        store.RecordRefreshStarted(oldActiveId, "OldActive", "/media/old-active.mkv", "Movie", "Movies", t0);
        store.RecordRefreshStarted(restartedId, "Restarted", "/media/restarted.mkv", "Movie", "Movies", t0);

        var reconciled = store.ReconcileActiveRefreshes(
            id =>
            {
                if (id == restartedId)
                {
                    // Simulate a fresh refresh starting while lookup is in progress
                    store.RecordRefreshStarted(restartedId, "Restarted", "/media/restarted.mkv", "Movie", "Movies", t0.AddSeconds(15));
                    return null;
                }

                return id == oldActiveId ? 42.0 : null;
            },
            gracePeriod: TimeSpan.FromSeconds(3),
            nowUtc: t0.AddSeconds(11));
        Assert(reconciled == 1, $"Expected 1 item reconciled (oldGoneId), got {reconciled}");
        var afterReconcileIds = store.GetSnapshot().ActiveRefreshes.Select(a => a.ItemId).ToHashSet();
        Assert(!afterReconcileIds.Contains(oldGoneId), "Expected oldGoneId removed");
        Assert(afterReconcileIds.Contains(youngId), "Expected youngId kept within grace period");
        Assert(afterReconcileIds.Contains(oldActiveId), "Expected oldActiveId kept while progress reported");
        Assert(afterReconcileIds.Contains(restartedId), "Expected restartedId kept after concurrent restart");

        var reconciledZero = store.ReconcileActiveRefreshes(_ => null, TimeSpan.Zero, t0.AddSeconds(16));
        Assert(reconciledZero == 3, $"Expected 3 remaining items reconciled with zero grace period, got {reconciledZero}");
        Assert(store.GetSnapshot().ActiveRefreshes.Count == 0, "Expected no active refreshes after zero-grace reconcile");

        // Stale refresh pruning
        var staleId = Guid.NewGuid();
        store.RecordRefreshStarted(staleId, "Stale", "/media/stale.mkv", "Movie", "Movies", t0);
        var pruned = store.PruneStaleRefreshes(TimeSpan.FromMinutes(30), t0.AddMinutes(45));
        Assert(pruned == 1, "Expected 1 stale refresh pruned");

        // Clear() preserves active refreshes while scanning, clears them when idle
        var duringScanId = Guid.NewGuid();
        store.RecordRefreshStarted(duringScanId, "DuringScan", "/media/scan.mkv", "Movie", "Movies", t0);
        store.SyncScanRunning(true);
        store.Clear();
        Assert(store.GetSnapshot().ActiveRefreshes.Count == 1, "Expected Clear() to preserve active refreshes while scan is running");
        store.SyncScanRunning(false);
        store.Clear();
        Assert(store.GetSnapshot().ActiveRefreshes.Count == 0, "Expected Clear() to clear active refreshes when idle");

        // Controller Snapshot & Clear
        store.RecordItemEvent("added", Guid.NewGuid(), "SnapItem", "/media/snap.mkv", "Movie", "Movies", "新增条目");
        var controller = new ScanMonitorController(store);
        var ctrlSnapResult = controller.GetSnapshot(limit: 1);
        Assert(ctrlSnapResult is ContentResult { ContentType: "application/json; charset=utf-8", Content: not null }, "Expected camelCase JSON ContentResult from GetSnapshot");
        var ctrlContent = (ContentResult)ctrlSnapResult;
        using (var doc = JsonDocument.Parse(ctrlContent.Content!))
        {
            var root = doc.RootElement;
            foreach (var key in new[] { "latestSeq", "serverTimeUtc", "task", "counters", "activeRefreshes", "entries", "libraries" })
            {
                Assert(root.TryGetProperty(key, out _), $"Expected camelCase property '{key}' in Snapshot JSON");
            }
            Assert(root.GetProperty("entries").GetArrayLength() == 1, "Controller snapshot limit failed");
        }
        var clearResult = controller.Clear();
        Assert(clearResult is NoContentResult, "Expected NoContent from Clear");
        var afterClear = store.GetSnapshot();
        Assert(afterClear.Entries.Count == 0 && afterClear.Counters.Added == 0, "Clear did not reset entries and counters");
    }
    finally
    {
        store.CloseSubscription(subId);
    }
}

// 2. ScanLogFilter & Log deduplication
{
    Assert(!ScanLogFilter.IsRelevant("Error", "Jellyfin.Plugin.ScanMonitor.ScanMonitorService", true), "Own namespace must be excluded");
    Assert(!ScanLogFilter.IsRelevant("Information", "MediaBrowser.Providers.Manager.ProviderManager", true), "INF must be excluded");
    Assert(ScanLogFilter.IsRelevant("WRN", "MediaBrowser.Providers.Movies.MovieMetadataService", false), "Relevant WRN must be accepted");
    Assert(ScanLogFilter.IsRelevant("ERR", "MediaBrowser.MediaEncoding.Encoder.MediaEncoder", false), "Relevant ERR must be accepted");
    Assert(!ScanLogFilter.IsRelevant("ERR", "Some.Other.Component", false), "Unrelated ERR when idle must be excluded");
    Assert(ScanLogFilter.IsRelevant("ERR", "Some.Other.Component", true), "Unrelated ERR during active scan must be accepted");

    var parsed = ScanLogFilter.ParseSerilogLine("[2026-12-28 16:00:01.234 +08:00] [ERR] [12] MediaBrowser.MediaEncoding.Encoder.MediaEncoder: ffprobe failed for /media/a.mkv");
    Assert(parsed is not null, "Failed to parse valid Serilog line");
    Assert(parsed!.Value.Level == "ERR", "Parsed level mismatch");
    Assert(parsed.Value.Category == "MediaBrowser.MediaEncoding.Encoder.MediaEncoder", "Parsed category mismatch");
    Assert(parsed.Value.Message.Contains("ffprobe failed"), "Parsed message mismatch");
    Assert(ScanLogFilter.ParseSerilogLine("not a log line") is null, "Invalid line should return null");

    var store = new ScanStateStore(maxEntriesOverride: 100);
    var now = DateTime.UtcNow;
    Assert(store.RecordLog(now, "Warning", "MediaBrowser.Providers.Test", "Dup message"), "First log should record");
    Assert(!store.RecordLog(now, "Warning", "MediaBrowser.Providers.Test", "Dup message"), "Duplicate log within window should be dropped");
    Assert(store.GetSnapshot(kind: "issues").Entries.Count == 1, "Expected 1 issue entry after dedup");
}

// 3. LogFileTailer: skip history, tail new lines, handle truncation & rotation
{
    var tempDir = Directory.CreateTempSubdirectory("scan-monitor-test-");
    try
    {
        var store = new ScanStateStore(maxEntriesOverride: 100);
        var log1 = Path.Combine(tempDir.FullName, "log_20261228.log");
        File.WriteAllText(log1, "[2026-12-28 15:00:00.000 +08:00] [ERR] [1] MediaBrowser.Providers.Old: Historical error\n", Encoding.UTF8);

        var tailer = new LogFileTailer(tempDir.FullName, store);
        tailer.Initialize();
        Assert(tailer.Poll() == 0, "Should skip historical lines on initialize");

        File.AppendAllText(log1,
            "[2026-12-28 16:00:00.000 +08:00] [INF] [2] MediaBrowser.Providers.Info: Ignored info\n" +
            "[2026-12-28 16:00:01.000 +08:00] [WRN] [2] MediaBrowser.Providers.Movies.MovieMetadataService: Timeout fetching metadata\n",
            Encoding.UTF8);
        Assert(tailer.Poll() == 1, "Expected 1 new warning tailed");

        // Simulate truncation
        File.WriteAllText(log1,
            "[2026-12-28 16:01:00.000 +08:00] [ERR] [3] MediaBrowser.MediaEncoding.MediaEncoder: After truncate\n",
            Encoding.UTF8);
        Assert(tailer.Poll() == 1, "Expected 1 error after file truncation");

        // Simulate rotation to newer file
        var log2 = Path.Combine(tempDir.FullName, "log_20261229.log");
        File.WriteAllText(log2,
            "[2026-12-29 00:00:01.000 +08:00] [ERR] [4] Emby.Server.Implementations.Library.LibraryManager: After rotation\n",
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(log2, DateTime.UtcNow.AddSeconds(5));
        Assert(tailer.Poll() == 1, "Expected 1 error after log rotation");

        var issues = store.GetSnapshot(kind: "issues");
        Assert(issues.Counters.Warnings == 1 && issues.Counters.Errors == 2,
            $"Unexpected counters: W={issues.Counters.Warnings}, E={issues.Counters.Errors}");

        // Tail Trickplay INF lines while ignoring non-Trickplay INF lines
        var tpItemId = Guid.NewGuid();
        File.AppendAllText(log2,
            $"[2026-12-29 00:00:02.000 +08:00] [INF] [5] MediaBrowser.Providers.Info: Still ignored info\n" +
            $"[2026-12-29 00:00:03.000 +08:00] [INF] [5] Jellyfin.Server.Implementations.Trickplay.TrickplayManager: Creating trickplay files at 320 width, for /media/movies/Test.mkv [ID: {tpItemId}]\n" +
            $"[2026-12-29 00:00:10.000 +08:00] [INF] [5] Jellyfin.Server.Implementations.Trickplay.TrickplayManager: Finished creation of trickplay files for /media/movies/Test.mkv\n",
            Encoding.UTF8);
        Assert(tailer.Poll() == 2, "Expected 2 trickplay INF events tailed");
        var tpSnap = store.GetSnapshot(kind: "trickplay");
        Assert(tpSnap.Entries.Count == 2, $"Expected 2 trickplay entries, got {tpSnap.Entries.Count}");
        Assert(tpSnap.Counters.TrickplayStarted == 1 && tpSnap.Counters.TrickplayCompleted == 1, "Unexpected trickplay counters from tailer");
    }
    finally
    {
        tempDir.Delete(recursive: true);
    }
}

// 4. Trickplay log parsing, store lifecycle, dedup, error clearing, task status, and Snapshot JSON
{
    const string tpCat = "Jellyfin.Server.Implementations.Trickplay.TrickplayManager";
    var tpId = Guid.NewGuid();

    // All 5 patterns
    var pStart = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, $"Creating trickplay files at 320 width, for /media/movies/A.mkv [ID: {tpId}]");
    Assert(pStart is { EventType: "trickplay_started", Width: 320, Path: "/media/movies/A.mkv" } && pStart.ItemId == tpId, "Trickplay started parse failed");

    var pDone = ScanLogFilter.TryParseTrickplayLog("Information", tpCat, "Finished creation of trickplay files for /media/movies/A.mkv");
    Assert(pDone is { EventType: "trickplay_completed", Path: "/media/movies/A.mkv" }, "Trickplay completed parse failed");

    System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
    var pDisc = ScanLogFilter.TryParseTrickplayLog("INFO", tpCat, "Discovered existing trickplay 320 - 10x10 (120 thumbnails, 10000ms interval) for /media/movies/B.mkv");
    Assert(pDisc is { EventType: "trickplay_info", Width: 320, Path: "/media/movies/B.mkv" } && pDisc.Detail.Contains("120 thumbnails") && pDisc.Detail.Contains("10000ms"), "Trickplay discovered parse failed");

    var pMoved = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Moved trickplay images for Interstellar to /media/movies/Interstellar.trickplay/320 - 10x10");
    Assert(pMoved is { EventType: "trickplay_info", ItemName: "Interstellar", Path: "/media/movies/Interstellar.trickplay/320 - 10x10" } && pMoved.Detail.Contains("Moved trickplay"), "Trickplay moved parse failed");

    var pOrphan = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Removed orphaned trickplay DB entry width=320 for /media/movies/C.mkv");
    Assert(pOrphan is { EventType: "trickplay_info", Width: 320, Path: "/media/movies/C.mkv" } && pOrphan.Detail.Contains("320px"), "Trickplay orphan removed parse failed");

    // Serilog-quoted log strings (from .log files) must unquote to match ScanLogProvider output
    var qStart = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, $"Creating trickplay files at 320 width, for \"/media/movies/A.mkv\" [ID: {tpId}]");
    Assert(qStart is { EventType: "trickplay_started", Width: 320, Path: "/media/movies/A.mkv" } && qStart.ItemId == tpId, "Quoted trickplay started parse failed");

    var qDone = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Finished creation of trickplay files for \"/media/movies/A.mkv\"");
    Assert(qDone is { EventType: "trickplay_completed", Path: "/media/movies/A.mkv" }, "Quoted trickplay completed parse failed");

    var qOrphan = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Removed orphaned trickplay DB entry width=320 for \"/media/movies/C.mkv\"");
    Assert(qOrphan is { EventType: "trickplay_info", Width: 320, Path: "/media/movies/C.mkv" }, "Quoted trickplay orphan parse failed");

    var qMoved = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Moved trickplay images for \"Interstellar\" to \"/media/movies/Interstellar.trickplay/320 - 10x10\"");
    Assert(qMoved is { EventType: "trickplay_info", ItemName: "Interstellar", Path: "/media/movies/Interstellar.trickplay/320 - 10x10" } && qMoved.Detail == "Moved trickplay images to /media/movies/Interstellar.trickplay/320 - 10x10", "Quoted trickplay moved parse failed");

    System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
    var pDiscZh = ScanLogFilter.TryParseTrickplayLog("INFO", tpCat, "Discovered existing trickplay 320 - 10x10 (120 thumbnails, 10000ms interval) for /media/movies/B.mkv");
    Assert(pDiscZh is { EventType: "trickplay_info" } && pDiscZh.Detail.Contains("120 张"), "zh-CN trickplay discovered parse failed");
    var qMovedZh = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Moved trickplay images for \"Interstellar\" to \"/media/movies/Interstellar.trickplay/320 - 10x10\"");
    Assert(qMovedZh is { EventType: "trickplay_info" } && qMovedZh.Detail == "已迁移预览图至 /media/movies/Interstellar.trickplay/320 - 10x10", "zh-CN quoted trickplay moved parse failed");
    System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");

    var qDisc = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Discovered existing trickplay 320 - 10x10 (120 thumbnails, 10000ms interval) for \"/media/movies/Say \\\"Hi\\\".mkv\"");
    Assert(qDisc is { EventType: "trickplay_info", Path: "/media/movies/Say \"Hi\".mkv" }, "Escaped-quote trickplay discovered parse failed");

    // Negative cases
    Assert(ScanLogFilter.TryParseTrickplayLog("WRN", tpCat, $"Creating trickplay files at 320 width, for /media/movies/A.mkv [ID: {tpId}]") is null, "WRN should not parse as INF trickplay event");
    Assert(ScanLogFilter.TryParseTrickplayLog("INF", "MediaBrowser.Providers.Trickplay.TrickplayProvider", "Finished creation of trickplay files for /media/a.mkv") is null, "Wrong category should not parse");
    Assert(ScanLogFilter.TryParseTrickplayLog("INF", tpCat, "Some unrelated info message") is null, "Unrelated message should return null");

    // Relevant WRN/ERR check for Trickplay category
    Assert(ScanLogFilter.IsRelevant("ERR", tpCat, false), "Trickplay ERR should be relevant even when idle");
    Assert(!ScanLogFilter.IsRelevant("INF", tpCat, true), "IsRelevant must remain false for INF");

    // Store lifecycle
    var store = new ScanStateStore(maxEntriesOverride: 100);
    store.SetItemResolver((id, path) => (id ?? Guid.Empty, "Movie A", path, "Movie", "Movies"));
    var t0 = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);

    Assert(store.RecordTrickplayLog(t0, pStart!), "First trickplay start should record");
    Assert(!store.RecordTrickplayLog(t0, pStart!), "Duplicate trickplay start within window should be dropped");
    Assert(!store.RecordTrickplayLog(t0, qStart!), "Quoted duplicate from LogFileTailer within window should be dropped");
    Assert(store.HasActiveWork, "Expected HasActiveWork=true during active trickplay");

    var activeSnap = store.GetSnapshot();
    Assert(activeSnap.ActiveRefreshes.Count == 1 && activeSnap.ActiveRefreshes[0].Kind == "trickplay" && activeSnap.ActiveRefreshes[0].Detail == "320px", "Expected active trickplay item");
    Assert(activeSnap.ActiveRefreshes[0].Name == "Movie A" && activeSnap.ActiveRefreshes[0].LibraryName == "Movies", "Expected resolved item name and library");

    // Ensure ReconcileActiveRefreshes does NOT evict trickplay items
    var reconciled = store.ReconcileActiveRefreshes(_ => null, TimeSpan.Zero, t0.AddSeconds(10));
    Assert(reconciled == 0 && store.GetSnapshot().ActiveRefreshes.Count == 1, "ReconcileActiveRefreshes must not touch active trickplay items");

    Assert(store.RecordTrickplayLog(t0.AddSeconds(12), pDone!), "Trickplay completed should record");
    var doneSnap = store.GetSnapshot(kind: "trickplay");
    Assert(doneSnap.ActiveRefreshes.Count == 0, "Active trickplay should be removed on completion");
    Assert(!store.HasActiveWork, "Expected HasActiveWork=false after trickplay completion");
    Assert(doneSnap.Counters.TrickplayStarted == 1 && doneSnap.Counters.TrickplayCompleted == 1, "Unexpected trickplay counters");
    Assert(doneSnap.Entries[0].Detail.Contains("12.0s") && doneSnap.Entries[0].Detail.Contains("320px"), $"Expected width and duration in completion detail, got: {doneSnap.Entries[0].Detail}");

    // Single-slot error clears active trickplay
    var pStart2 = ScanLogFilter.TryParseTrickplayLog("INF", tpCat, $"Creating trickplay files at 320 width, for /media/movies/Fail.mkv [ID: {Guid.NewGuid()}]");
    store.RecordTrickplayLog(t0.AddSeconds(20), pStart2!);
    Assert(store.GetSnapshot().ActiveRefreshes.Count == 1, "Expected 1 active trickplay before error");
    store.RecordLog(t0.AddSeconds(22), "Error", tpCat, "Error creating trickplay images.");
    Assert(store.GetSnapshot().ActiveRefreshes.Count == 0, "Trickplay error should clear active trickplay");

    // UpdateTrickplayTaskStatus & Snapshot JSON fields
    store.UpdateTrickplayTaskStatus(new TaskStatusSnapshot(
        IsScanRunning: true,
        TaskName: "生成进度条预览图",
        TaskKey: "RefreshTrickplayImages",
        State: "Running",
        Progress: 33.5,
        StartedUtc: t0,
        LastCompletedUtc: null,
        LastResultStatus: null,
        LastErrorMessage: null),
        recordEntry: true,
        entryDetail: "开始执行预览图生成任务",
        forceBroadcast: true);
    Assert(store.HasActiveWork, "Expected HasActiveWork=true while trickplay task running");

    var controller = new ScanMonitorController(store);
    var res = (ContentResult)controller.GetSnapshot(limit: 10);
    using (var doc = JsonDocument.Parse(res.Content!))
    {
        var root = doc.RootElement;
        Assert(root.TryGetProperty("trickplayTask", out var tpTask), "Expected trickplayTask in snapshot JSON");
        Assert(tpTask.GetProperty("taskKey").GetString() == "RefreshTrickplayImages", "Unexpected trickplayTask.taskKey");
        Assert(tpTask.GetProperty("isScanRunning").GetBoolean(), "Expected trickplayTask.isScanRunning=true");
        var counters = root.GetProperty("counters");
        Assert(counters.GetProperty("trickplayStarted").GetInt64() == 2, "Expected trickplayStarted=2");
        Assert(counters.GetProperty("trickplayCompleted").GetInt64() == 1, "Expected trickplayCompleted=1");
    }
}

Console.WriteLine("scan-monitor tests passed");
