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

        var reasonText = ScanStateStore.FormatUpdateReason(ItemUpdateType.MetadataImport | ItemUpdateType.ImageUpdate);
        Assert(reasonText.Contains("元数据导入") && reasonText.Contains("图片更新"), $"Unexpected reason text: {reasonText}");
        Assert(ScanStateStore.FormatUpdateReason(ItemUpdateType.None) == "无变化", "None reason label mismatch");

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

        // Stale refresh pruning
        var staleId = Guid.NewGuid();
        store.RecordRefreshStarted(staleId, "Stale", "/media/stale.mkv", "Movie", "Movies", t0);
        var pruned = store.PruneStaleRefreshes(TimeSpan.FromMinutes(30), t0.AddMinutes(45));
        Assert(pruned == 1, "Expected 1 stale refresh pruned");

        // Controller Snapshot & Clear
        var controller = new ScanMonitorController(store);
        var ctrlSnapResult = controller.GetSnapshot(limit: 10);
        Assert(ctrlSnapResult is ContentResult { ContentType: "application/json; charset=utf-8", Content: not null }, "Expected camelCase JSON ContentResult from GetSnapshot");
        var ctrlContent = (ContentResult)ctrlSnapResult;
        using (var doc = JsonDocument.Parse(ctrlContent.Content!))
        {
            var root = doc.RootElement;
            foreach (var key in new[] { "latestSeq", "serverTimeUtc", "task", "counters", "activeRefreshes", "entries", "libraries" })
            {
                Assert(root.TryGetProperty(key, out _), $"Expected camelCase property '{key}' in Snapshot JSON");
            }
            Assert(root.GetProperty("entries").GetArrayLength() == 10, "Controller snapshot limit failed");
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
    }
    finally
    {
        tempDir.Delete(recursive: true);
    }
}

Console.WriteLine("scan-monitor tests passed");
