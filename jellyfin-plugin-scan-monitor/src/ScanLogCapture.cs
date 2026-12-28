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
        "Jellyfin.Server.Implementations.IO."
    ];

    [GeneratedRegex(@"^\[(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)?(?: [+-]\d{2}:\d{2})?)\]\s+\[(?<lvl>[A-Z]+)\]\s+(?:\[[^\]]*\]\s+)?(?<cat>[^:\s]+):\s?(?<msg>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex SerilogLineRegex();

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
            logLevel >= LogLevel.Warning &&
            !category.StartsWith("Jellyfin.Plugin.ScanMonitor", StringComparison.Ordinal);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!Plugin.Settings.CaptureLogs || logLevel < LogLevel.Warning)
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
