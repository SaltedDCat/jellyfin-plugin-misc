using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.MultiSource;

public sealed record VideoFileDescriptor(Guid Id, string Path, string Name, string Type = "Video");

public sealed record IndexIssue(string Kind, string Path, string Reason, DateTime CheckedUtc,
    Guid? ItemId = null, string? Name = null, string? ItemType = null, int? MirrorCount = null);

public sealed record ParsedNstrmContent(
    string Url,
    string? DisplayNameOverride,
    string? KeyOverride,
    int? PriorityOverride,
    IReadOnlyDictionary<string, string> Headers,
    MediaProtocol Protocol,
    bool IsRemote);

public sealed record MirrorSourceEntry
{
    public string SourceId { get; set; } = "";
    public Guid OwnerVersionId { get; set; }
    public string SourceKey { get; set; } = "";
    public string RawLabel { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string TargetUrl { get; set; } = "";
    public MediaProtocol Protocol { get; set; } = MediaProtocol.Http;
    public bool IsRemote { get; set; } = true;
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Priority { get; set; } = 100;
}

public sealed class SourceOptionDto
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public bool IsPrimary { get; set; }
    public bool IsRemote { get; set; }
    public string Protocol { get; set; } = "File";
    public int Priority { get; set; }
}

public sealed class ItemSourcesResponse
{
    public string ItemId { get; set; } = "";
    public bool RememberWebSelection { get; set; } = true;
    public Dictionary<string, List<SourceOptionDto>> Versions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> DefaultSourceIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ScanSummaryDto
{
    public int DirectoriesScanned { get; set; }
    public int VideosIndexed { get; set; }
    public int MirrorsIndexed { get; set; }
    public int Errors { get; set; }
    public DateTime CompletedAtUtc { get; set; }
}

public sealed class AdminStatusDto
{
    public bool Enabled { get; set; }
    public bool IsScanning { get; set; }
    public int VersionsWithMirrors { get; set; }
    public int TotalMirrors { get; set; }
    public int DuplicatePaths { get; set; }
    public int FailedDirectories { get; set; }
    public int MissingVideos { get; set; }
    public int UnindexedMirrors { get; set; }
    public int TrackedDirectories { get; set; }
    public DateTime? LastScanUtc { get; set; }
    public ScanSummaryDto? LastScanSummary { get; set; }
}

public sealed class PersistedIndexState
{
    public DateTime? LastScanUtc { get; set; }
    public List<MirrorSourceEntry> Entries { get; set; } = [];
}
