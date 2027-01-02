using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScanMonitor;

internal static partial class ScanLogFilter
{
    private static readonly string[] RelevantCategoryPrefixes =
    [
        "MediaBrowser.Providers.",
        "Emby.Server.Implementations.Library.",
        "Jellyfin.Server.Implementations.Library.",
        "MediaBrowser.MediaEncoding.",
        "MediaBrowser.LocalMetadata.",
        "MediaBrowser.XbmcMetadata.",
        "MediaBrowser.Controller.Entities.",
        "MediaBrowser.Controller.Providers.",
        "Emby.Server.Implementations.IO.",
        "Jellyfin.Server.Implementations.IO.",
        "Jellyfin.Server.Implementations.Trickplay."
    ];

    private const string TrickplayCategoryPrefix = "Jellyfin.Server.Implementations.Trickplay.";

    [GeneratedRegex(@"^\[(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)?(?: [+-]\d{2}:\d{2})?)\]\s+\[(?<lvl>[A-Z]+)\]\s+(?:\[[^\]]*\]\s+)?(?<cat>[^:\s]+):\s?(?<msg>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex SerilogLineRegex();

    [GeneratedRegex(@"^Creating trickplay files at (?<width>\d+) width, for (?<path>.+?) \[ID: (?<id>[0-9a-fA-F-]+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex TrickplayStartedRegex();

    [GeneratedRegex(@"^Finished creation of trickplay files for (?<path>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrickplayCompletedRegex();

    [GeneratedRegex(@"^Discovered existing trickplay (?<width>\d+) - (?<tw>\d+)x(?<th>\d+) \((?<count>\d+) thumbnails, (?<interval>\d+)ms interval\) for (?<path>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrickplayDiscoveredRegex();

    [GeneratedRegex(@"^Moved trickplay images for (?<name>.+?) to (?<location>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrickplayMovedRegex();

    [GeneratedRegex(@"^Removed orphaned trickplay DB entry width=(?<width>\d+) for (?<path>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrickplayOrphanRemovedRegex();

    internal static bool IsTrickplayCategory(string category) =>
        !string.IsNullOrWhiteSpace(category) &&
        category.StartsWith(TrickplayCategoryPrefix, StringComparison.Ordinal);

    internal static bool IsInfoLevel(string level) =>
        level.ToUpperInvariant() is "INF" or "INFO" or "INFORMATION";

    private static string UnquoteSerilogValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            return trimmed[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        return trimmed;
    }

    internal static TrickplayLogEvent? TryParseTrickplayLog(string level, string category, string message)
    {
        if (!IsTrickplayCategory(category) || !IsInfoLevel(level) || string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var trimmed = message.Trim();

        var started = TrickplayStartedRegex().Match(trimmed);
        if (started.Success)
        {
            var width = int.TryParse(started.Groups["width"].Value, out var w) ? w : (int?)null;
            var path = UnquoteSerilogValue(started.Groups["path"].Value);
            Guid? itemId = Guid.TryParse(started.Groups["id"].Value, out var parsedId) ? parsedId : null;
            var detail = width.HasValue
                ? Plugin.T($"Started generating trickplay ({width.Value}px)", $"开始生成预览图（{width.Value}px）")
                : Plugin.T("Started generating trickplay", "开始生成预览图");
            return new TrickplayLogEvent("trickplay_started", width, path, itemId, null, detail);
        }

        var completed = TrickplayCompletedRegex().Match(trimmed);
        if (completed.Success)
        {
            var path = UnquoteSerilogValue(completed.Groups["path"].Value);
            return new TrickplayLogEvent("trickplay_completed", null, path, null, null,
                Plugin.T("Trickplay generation completed", "预览图生成完成"));
        }

        var discovered = TrickplayDiscoveredRegex().Match(trimmed);
        if (discovered.Success)
        {
            var width = int.TryParse(discovered.Groups["width"].Value, out var w) ? w : (int?)null;
            var count = discovered.Groups["count"].Value;
            var interval = discovered.Groups["interval"].Value;
            var path = UnquoteSerilogValue(discovered.Groups["path"].Value);
            var widthText = width.HasValue
                ? (Plugin.IsChinese ? $"{width.Value}px，" : $"{width.Value}px, ")
                : string.Empty;
            var detail = Plugin.IsChinese
                ? $"发现已有预览图（{widthText}{count} 张，间隔 {interval}ms）"
                : $"Discovered existing trickplay ({widthText}{count} thumbnails, {interval}ms interval)";
            return new TrickplayLogEvent("trickplay_info", width, path, null, null, detail);
        }

        var moved = TrickplayMovedRegex().Match(trimmed);
        if (moved.Success)
        {
            var name = UnquoteSerilogValue(moved.Groups["name"].Value);
            var location = UnquoteSerilogValue(moved.Groups["location"].Value);
            return new TrickplayLogEvent("trickplay_info", null, location, null, name,
                Plugin.T($"Moved trickplay images to {location}", $"已迁移预览图至 {location}"));
        }

        var orphan = TrickplayOrphanRemovedRegex().Match(trimmed);
        if (orphan.Success)
        {
            var width = int.TryParse(orphan.Groups["width"].Value, out var w) ? w : (int?)null;
            var path = UnquoteSerilogValue(orphan.Groups["path"].Value);
            var detail = width.HasValue
                ? Plugin.T($"Removed orphaned trickplay record ({width.Value}px)", $"移除孤立预览图记录（{width.Value}px）")
                : Plugin.T("Removed orphaned trickplay record", "移除孤立预览图记录");
            return new TrickplayLogEvent("trickplay_info", width, path, null, null, detail);
        }

        return null;
    }

    internal static string NormalizeLevel(string level)
    {
        return level.ToUpperInvariant() switch
        {
            "WRN" or "WARN" or "WARNING" => "warning",
            "ERR" or "ERROR" or "FTL" or "FATAL" or "CRT" or "CRITICAL" => "error",
            _ => string.Empty
        };
    }

    internal static bool IsRelevant(string level, string category, bool isScanActive)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        if (category.StartsWith("Jellyfin.Plugin.ScanMonitor", StringComparison.Ordinal))
        {
            return false;
        }

        var normalized = NormalizeLevel(level);
        if (normalized.Length == 0)
        {
            return false;
        }

        foreach (var prefix in RelevantCategoryPrefixes)
        {
            if (category.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return isScanActive && normalized == "error";
    }

    internal static (DateTime TimestampUtc, string Level, string Category, string Message)? ParseSerilogLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var match = SerilogLineRegex().Match(line);
        if (!match.Success)
        {
            return null;
        }

        var tsRaw = match.Groups["ts"].Value;
        DateTime timestampUtc;
        if (DateTimeOffset.TryParse(tsRaw, out var dto))
        {
            timestampUtc = dto.UtcDateTime;
        }
        else if (DateTime.TryParse(tsRaw, out var dt))
        {
            timestampUtc = DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime();
        }
        else
        {
            timestampUtc = DateTime.UtcNow;
        }

        var level = match.Groups["lvl"].Value;
        var category = match.Groups["cat"].Value;
        var message = match.Groups["msg"].Value.Trim();
        return (timestampUtc, level, category, message);
    }
}

internal sealed class ScanLogProvider(ScanStateStore store) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ScanLogger(categoryName, store);

    public void Dispose()
    {
    }

    private sealed class ScanLogger(string category, ScanStateStore store) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            !category.StartsWith("Jellyfin.Plugin.ScanMonitor", StringComparison.Ordinal) &&
            (logLevel >= LogLevel.Warning ||
             (logLevel == LogLevel.Information && ScanLogFilter.IsTrickplayCategory(category)));

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!Plugin.Settings.CaptureLogs)
            {
                return;
            }

            if (logLevel == LogLevel.Information)
            {
                if (!ScanLogFilter.IsTrickplayCategory(category))
                {
                    return;
                }

                var infoMessage = formatter(state, exception);
                var trickplayEvent = ScanLogFilter.TryParseTrickplayLog("Information", category, infoMessage);
                if (trickplayEvent is not null)
                {
                    store.RecordTrickplayLog(DateTime.UtcNow, trickplayEvent);
                }

                return;
            }

            if (logLevel < LogLevel.Warning)
            {
                return;
            }

            var level = logLevel switch
            {
                LogLevel.Warning => "Warning",
                LogLevel.Error => "Error",
                LogLevel.Critical => "Critical",
                _ => string.Empty
            };

            if (!ScanLogFilter.IsRelevant(level, category, store.HasActiveWork))
            {
                return;
            }

            var message = formatter(state, exception);
            if (exception is not null)
            {
                var exText = $"{exception.GetType().Name}: {exception.Message}";
                message = string.IsNullOrWhiteSpace(message) ? exText : $"{message} | {exText}";
            }

            if (!string.IsNullOrWhiteSpace(message))
            {
                store.RecordLog(DateTime.UtcNow, level, category, message);
            }
        }
    }
}

internal sealed class LogFileTailer(string logDirectory, ScanStateStore store)
{
    private const int MaxLinesPerPoll = 500;
    private string? _currentFile;
    private long _offset;
    private bool _initialized;

    public void Initialize()
    {
        try
        {
            var latest = FindLatestLogFile();
            if (latest is not null)
            {
                _currentFile = latest.FullName;
                _offset = latest.Length;
            }
            _initialized = true;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public int Poll()
    {
        if (!_initialized)
        {
            Initialize();
            return 0;
        }

        try
        {
            var latest = FindLatestLogFile();
            if (latest is null)
            {
                return 0;
            }

            if (!string.Equals(_currentFile, latest.FullName, StringComparison.Ordinal))
            {
                _currentFile = latest.FullName;
                _offset = 0;
            }
            else if (latest.Length < _offset)
            {
                _offset = 0;
            }
            else if (latest.Length == _offset)
            {
                return 0;
            }

            using var stream = new FileStream(
                latest.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(_offset, SeekOrigin.Begin);

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            var recorded = 0;
            var linesRead = 0;
            while (linesRead < MaxLinesPerPoll)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                linesRead++;
                var parsed = ScanLogFilter.ParseSerilogLine(line);
                if (parsed is not { } item)
                {
                    continue;
                }

                var trickplayEvent = ScanLogFilter.TryParseTrickplayLog(item.Level, item.Category, item.Message);
                if (trickplayEvent is not null)
                {
                    if (store.RecordTrickplayLog(item.TimestampUtc, trickplayEvent))
                    {
                        recorded++;
                    }

                    continue;
                }

                if (!ScanLogFilter.IsRelevant(item.Level, item.Category, store.HasActiveWork))
                {
                    continue;
                }

                if (store.RecordLog(item.TimestampUtc, item.Level, item.Category, item.Message))
                {
                    recorded++;
                }
            }

            _offset = stream.Position;
            return recorded;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private FileInfo? FindLatestLogFile()
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
        {
            return null;
        }

        return new DirectoryInfo(logDirectory)
            .EnumerateFiles("*.log")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }
}
