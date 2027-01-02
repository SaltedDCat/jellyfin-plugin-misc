using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoPersonAvatar;

public sealed record PersonAvatarStats(
    bool Enabled,
    int PeopleWithImages,
    int LocalFilesCount,
    long LocalFilesBytes,
    string PeopleMetadataPath);

public sealed record CleanupResult(
    bool Success,
    int ClearedPeopleCount,
    int DeletedFilesCount,
    long FreedBytes,
    int RemovedEmptyDirsCount,
    int FailedFilesCount,
    string Message);

internal sealed record DirectoryScanStats(int FileCount, long TotalBytes);

internal sealed record DirectoryCleanResult(
    int DeletedFilesCount,
    long FreedBytes,
    int RemovedEmptyDirsCount,
    int FailedFilesCount);

public sealed class PersonAvatarCleanupService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tbn", ".avif"
    };

    private readonly ILibraryManager _libraryManager;
    private readonly IServerConfigurationManager _configurationManager;
    private readonly ILogger<PersonAvatarCleanupService> _logger;
    private readonly SemaphoreSlim _cleanupLock = new(1, 1);

    public PersonAvatarCleanupService(
        ILibraryManager libraryManager,
        IServerConfigurationManager configurationManager,
        ILogger<PersonAvatarCleanupService> logger)
    {
        _libraryManager = libraryManager;
        _configurationManager = configurationManager;
        _logger = logger;
    }

    public PersonAvatarStats GetStats()
    {
        var peoplePath = _configurationManager.ApplicationPaths.PeoplePath;
        var people = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Recursive = true
        });

        var peopleWithImages = 0;
        foreach (var item in people)
        {
            if (item.ImageInfos is { Length: > 0 })
            {
                peopleWithImages++;
            }
        }

        var dirStats = ScanPeopleDirectory(peoplePath);
        return new PersonAvatarStats(
            Plugin.Settings.Enabled,
            peopleWithImages,
            dirStats.FileCount,
            dirStats.TotalBytes,
            peoplePath);
    }

    public async Task<CleanupResult> CleanupAsync(CancellationToken cancellationToken)
    {
        if (!await _cleanupLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new CleanupResult(false, 0, 0, 0, 0, 0, Plugin.T(
                "Cleanup is already in progress. Please wait.",
                "清理任务正在进行中，请稍候。"));
        }

        try
        {
            var peoplePath = _configurationManager.ApplicationPaths.PeoplePath;
            var canonicalRoot = GetCanonicalRootPrefix(peoplePath);

            var people = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Person],
                Recursive = true
            });

            var clearedPeople = 0;
            var deletedFiles = 0;
            long freedBytes = 0;
            var failedFiles = 0;

            foreach (var item in people)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (item is not Person person || person.ImageInfos is not { Length: > 0 } images)
                {
                    continue;
                }

                var pathsToDelete = new List<string>();
                foreach (var image in images)
                {
                    if (image is null || !image.IsLocalFile || string.IsNullOrWhiteSpace(image.Path))
                    {
                        continue;
                    }

                    if (IsPathInsideRoot(image.Path, canonicalRoot))
                    {
                        pathsToDelete.Add(image.Path);
                    }
                }

                person.RemoveImages(images);
                await person.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken).ConfigureAwait(false);
                clearedPeople++;

                foreach (var path in pathsToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    try
                    {
                        var length = new FileInfo(path).Length;
                        File.Delete(path);
                        deletedFiles++;
                        freedBytes += length;
                    }
                    catch (Exception ex)
                    {
                        failedFiles++;
                        _logger.LogWarning(ex, "Failed to delete person avatar file {Path}", path);
                    }
                }
            }

            var dirResult = CleanPeopleDirectory(peoplePath, _logger);
            deletedFiles += dirResult.DeletedFilesCount;
            freedBytes += dirResult.FreedBytes;
            failedFiles += dirResult.FailedFilesCount;

            var message = Plugin.IsChinese
                ? $"清理完成：已清除 {clearedPeople} 位演职员的图片记录，删除 {deletedFiles} 个文件，释放 {FormatBytes(freedBytes)}，移除 {dirResult.RemovedEmptyDirsCount} 个空目录" +
                    (failedFiles > 0 ? $"（{failedFiles} 个文件删除失败，请查看日志）。" : "。")
                : $"Cleanup completed: cleared image records for {clearedPeople} people, deleted {deletedFiles} files, freed {FormatBytes(freedBytes)}, and removed {dirResult.RemovedEmptyDirsCount} empty directories" +
                    (failedFiles > 0 ? $" ({failedFiles} files failed to delete; check logs)." : ".");

            _logger.LogInformation("{Message}", message);

            return new CleanupResult(
                true,
                clearedPeople,
                deletedFiles,
                freedBytes,
                dirResult.RemovedEmptyDirsCount,
                failedFiles,
                message);
        }
        finally
        {
            _cleanupLock.Release();
        }
    }

    internal static DirectoryScanStats ScanPeopleDirectory(string peoplePath)
    {
        if (string.IsNullOrWhiteSpace(peoplePath) || !Directory.Exists(peoplePath))
        {
            return new DirectoryScanStats(0, 0);
        }

        var count = 0;
        long bytes = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var filePath in Directory.EnumerateFiles(peoplePath, "*", options))
        {
            if (!ImageExtensions.Contains(Path.GetExtension(filePath)))
            {
                continue;
            }

            try
            {
                bytes += new FileInfo(filePath).Length;
                count++;
            }
            catch
            {
                // Ignore files that disappear or cannot be read during scan.
            }
        }

        return new DirectoryScanStats(count, bytes);
    }

    internal static DirectoryCleanResult CleanPeopleDirectory(string peoplePath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(peoplePath) || !Directory.Exists(peoplePath))
        {
            return new DirectoryCleanResult(0, 0, 0, 0);
        }

        var deletedFiles = 0;
        long freedBytes = 0;
        var failedFiles = 0;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var filePath in Directory.EnumerateFiles(peoplePath, "*", options).ToList())
        {
            if (!ImageExtensions.Contains(Path.GetExtension(filePath)))
            {
                continue;
            }

            try
            {
                var length = new FileInfo(filePath).Length;
                File.Delete(filePath);
                deletedFiles++;
                freedBytes += length;
            }
            catch (Exception ex)
            {
                failedFiles++;
                logger?.LogWarning(ex, "Failed to delete person avatar file {Path}", filePath);
            }
        }

        var removedDirs = 0;
        var directories = Directory.EnumerateDirectories(peoplePath, "*", options)
            .OrderByDescending(d => d.Length)
            .ToList();

        foreach (var dir in directories)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, false);
                    removedDirs++;
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Failed to remove empty person directory {Directory}", dir);
            }
        }

        return new DirectoryCleanResult(deletedFiles, freedBytes, removedDirs, failedFiles);
    }

    private static string GetCanonicalRootPrefix(string rootPath)
    {
        var full = Path.GetFullPath(rootPath);
        return full.EndsWith(Path.DirectorySeparatorChar)
            ? full
            : full + Path.DirectorySeparatorChar;
    }

    private static bool IsPathInsideRoot(string candidatePath, string canonicalRootPrefix)
    {
        try
        {
            var fullCandidate = Path.GetFullPath(candidatePath);
            return fullCandidate.StartsWith(canonicalRootPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:F2} {units[unit]}";
    }
}
