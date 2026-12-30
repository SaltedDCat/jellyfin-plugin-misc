namespace Jellyfin.Plugin.ScanMonitor;

public sealed record ActiveRefreshInfo(
    Guid ItemId,
    string Name,
    string Path,
    string ItemType,
    string LibraryName,
    double Progress,
    DateTime StartedUtc,
    DateTime UpdatedUtc,
    string Kind = "refresh",
    string? Detail = null);

public sealed record ScanEntry(
    long Seq,
    DateTime TimestampUtc,
    string Kind,
    string ItemName,
    string Path,
    string ItemType,
    string LibraryName,
    string Detail,
    string? Category = null,
    Guid? ItemId = null);

public sealed record TaskStatusSnapshot(
    bool IsScanRunning,
    string? TaskName,
    string? TaskKey,
    string State,
    double? Progress,
    DateTime? StartedUtc,
    DateTime? LastCompletedUtc,
    string? LastResultStatus,
    string? LastErrorMessage);

public sealed record ScanCounters(
    long Added,
    long Updated,
    long Removed,
    long RefreshStarted,
    long RefreshCompleted,
    long Warnings,
    long Errors,
    long TrickplayStarted = 0,
    long TrickplayCompleted = 0);

public sealed record ScanSnapshot(
    long LatestSeq,
    DateTime ServerTimeUtc,
    TaskStatusSnapshot Task,
    ScanCounters Counters,
    IReadOnlyList<ActiveRefreshInfo> ActiveRefreshes,
    IReadOnlyList<ScanEntry> Entries,
    IReadOnlyList<string> Libraries,
    TaskStatusSnapshot? TrickplayTask = null);

public sealed record SseMessage(string EventType, string DataJson);

internal sealed record TrickplayLogEvent(
    string EventType,
    int? Width,
    string Path,
    Guid? ItemId,
    string? ItemName,
    string Detail);
