using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.MultiSource;

public sealed record MissingTarget(Guid ItemId, string Path);
public sealed record MissingReview(Guid ItemId, Guid? Owner, Guid? Primary, int UserRows, int ManualLinks,
    bool HasDependents, bool ConfirmedMissing)
{
    public bool Eligible => ConfirmedMissing && !HasDependents && ManualLinks == 0 && UserRows == 0;
}

// Maintenance is explicit and independent of scanning. No filesystem deletion or automatic pruning.
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("MultiSource/Admin/Missing")]
public sealed class MissingVideoController(NstrmIndexService index, IDbContextFactory<JellyfinDbContext> factory,
    ILibraryManager library, IItemPersistenceService persistence, IBackupService backups) : ControllerBase
{
    private static readonly SemaphoreSlim Gate = new(1);

    internal static bool Absent(string path, bool missingDirectory)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(path) is not { } dir) return false;
        var target = missingDirectory ? dir : path;
        if (Path.GetDirectoryName(target) is not { } parent) return false;
        try
        {
            // An inaccessible mount or a dangling symlink must not pass as a missing file.
            return !System.IO.File.Exists(path) && !Directory.Exists(path) &&
                !Directory.EnumerateFileSystemEntries(parent).Contains(target, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private MissingReview Review(JellyfinDbContext db, MissingTarget target, IReadOnlyList<IndexIssue> issues)
    {
        var id = target.ItemId;
        var video = db.BaseItems.AsNoTracking().SingleOrDefault(v => v.Id == id);
        var issue = issues.FirstOrDefault(i => i.ItemId == id &&
            (i.Kind == "MissingVideo" || (i.Kind == "DirectoryError" && i.Reason == nameof(DirectoryNotFoundException))));
        var missing = issue != null && video?.Path == target.Path && !string.IsNullOrWhiteSpace(target.Path)
            && issue.Path == (issue.Kind == "DirectoryError" ? Path.GetDirectoryName(target.Path) : target.Path)
            && Absent(target.Path, issue.Kind == "DirectoryError");
        var dependents = db.BaseItems.Any(v => v.OwnerId == id || v.ParentId == id || v.PrimaryVersionId == id)
            || db.AncestorIds.Any(a => a.ParentItemId == id && a.ItemId != id)
            || db.LinkedChildren.Any(l => l.ParentId == id);
        var links = db.LinkedChildren.Count(l => l.ChildId == id &&
            l.ChildType != LinkedChildType.LocalAlternateVersion && l.ChildType != LinkedChildType.LinkedAlternateVersion);
        return new(id, video?.OwnerId, video?.PrimaryVersionId, db.UserData.Count(u => u.ItemId == id),
            links, dependents, missing);
    }

    [HttpPost("Review")]
    public ActionResult<MissingReview[]> Preview([FromBody] MissingTarget[] targets)
    {
        if (targets.Length is < 1 or > 100) return BadRequest();
        using var db = factory.CreateDbContext();
        var issues = index.GetIssues();
        return Ok(targets.Select(t => Review(db, t, issues)).ToArray());
    }

    [HttpPost("Remove")]
    public async Task<IActionResult> Remove([FromBody] MissingTarget[] targets, [FromQuery] DateTimeOffset backupDate,
        CancellationToken token)
    {
        if (targets.Length is < 1 or > 100 || targets.Select(t => t.ItemId).Distinct().Count() != targets.Length)
            return BadRequest();
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var archives = await backups.EnumerateBackups().ConfigureAwait(false);
            if (!archives.Any(b => b.Options.Database && b.DateCreated == backupDate &&
                b.DateCreated >= DateTimeOffset.UtcNow.AddHours(-2))) return Conflict("Recent database backup required");
            using var db = factory.CreateDbContext();
            var issues = index.GetIssues();
            var reviews = targets.Select(t => Review(db, t, issues)).ToArray();
            if (library.IsScanRunning || index.GetStatus().IsScanning || reviews.Any(r => !r.Eligible)) return Conflict(reviews);
            token.ThrowIfCancellationRequested();
            // Use Jellyfin's transactional persistence layer only. Restart to invalidate cached version groups.
            persistence.DeleteItem(targets.Select(t => t.ItemId).ToArray());
            return Ok(new { Removed = targets.Length, RestartRequired = true });
        }
        finally
        {
            Gate.Release();
        }
    }
}
