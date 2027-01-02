using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MultiSource;

public sealed class NstrmScanTask(NstrmIndexService index, ILogger<NstrmScanTask> logger) : IScheduledTask
{
    public string Name => Plugin.T("Scan Multi-Source Mirror Files (NSTRM)", "扫描多源镜像文件 (NSTRM)");
    public string Key => "SaltedDCatMultiSourceScan";
    public string Description => Plugin.T(
        "Scans library directories for .nstrm and other sidecar mirror files and builds the multi-source index for each video version.",
        "扫描媒体库目录中的 .nstrm 等伴生镜像文件，并为各视频版本建立多播放源索引。");
    public string Category => "SaltedDCat Multi Source";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
        }
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var summary = await index.ScanAllAsync(progress, cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "MultiSource 扫描完成：目录 {Dirs}，视频版本 {Videos}，镜像源 {Mirrors}，错误 {Errors}",
            summary.DirectoriesScanned,
            summary.VideosIndexed,
            summary.MirrorsIndexed,
            summary.Errors);
    }
}
