using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoPersonAvatar;

internal sealed class ImagePrewarmService(
    IUserManager users,
    ILibraryManager library,
    ImageCatalog catalog,
    ImageJournal journal,
    IImageProcessor processor,
    ITaskManager tasks,
    ILogger<ImagePrewarmService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _changesFirst = new(1, 1);
    private readonly Lock _wakeGate = new();

    internal static bool Enabled => Plugin.Settings.ImageSyncEnabled && Plugin.Settings.ImagePrewarmEnabled;

    internal void Register(Guid user, ArtworkProfile profile)
    {
        journal.RegisterProfile(user, profile);
        Signal();
    }

    private void Signal()
    {
        lock (_wakeGate)
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
    {
        if (args.Result.Key == "RefreshLibrary") Signal();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        tasks.TaskCompleted += OnTaskCompleted;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (Enabled)
                    {
                        await _changesFirst.WaitAsync(stoppingToken).ConfigureAwait(false);
                        try
                        {
                            await WarmChanges(stoppingToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            _changesFirst.Release();
                        }
                    }
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(e, "Background artwork prewarm failed; it will retry on the next pass");
                }

                await _wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            tasks.TaskCompleted -= OnTaskCompleted;
        }
    }

    private async Task WarmChanges(CancellationToken cancellationToken)
    {
        var log = journal.Read(null);
        foreach (var profile in journal.GetProfiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Enabled) return;
            var since = profile.Epoch == log.Epoch ? Math.Clamp(profile.Version, log.Floor, log.Version) : log.Floor;
            if (since == log.Version)
            {
                if (profile.Epoch != log.Epoch || profile.Version != since)
                    journal.AdvanceProfile(profile, since, log.Epoch);
                continue;
            }

            var version = await WarmPages(profile, since, null, cancellationToken).ConfigureAwait(false);
            if (version.HasValue)
                journal.AdvanceProfile(profile, version.Value, log.Epoch);
        }
    }

    internal async Task WarmExistingAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!Enabled) return;
        Signal();
        var profiles = journal.GetProfiles();
        for (var i = 0; i < profiles.Count && Enabled; i++)
        {
            var index = i;
            await WarmPages(profiles[i], null, value => progress.Report((index + value) * 100 / profiles.Count),
                cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }

    private async Task<long?> WarmPages(RegisteredArtworkProfile profile, long? since, Action<double>? progress,
        CancellationToken cancellationToken)
    {
        if (users.GetUserById(profile.User) is not { } user || user.HasPermission(PermissionKind.IsDisabled))
            return null;

        var cache = (PrewarmedImageProcessor)processor;
        string? page = null;
        var processed = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Enabled || catalog.Read(user, since, null, page, prewarm: true) is not { } snapshot) return null;
            foreach (var row in snapshot.Items)
            {
                var jobs = row.Images.SelectMany(image => profile.Profile.Variants(row, image)).Distinct();
                foreach (var request in jobs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Enabled) return null;
                    if (!ImagePrewarmController.Valid(request)) continue;
                    if (since is null)
                    {
                        await _changesFirst.WaitAsync(cancellationToken).ConfigureAwait(false);
                        _changesFirst.Release();
                    }

                    if (!Enabled) return null;
                    await cache.StageAsync(library, request, cancellationToken).ConfigureAwait(false);
                }

                processed++;
            }

            if (snapshot.Total > 0) progress?.Invoke(Math.Min(1, (double)processed / snapshot.Total));
            page = snapshot.Page;
            if (page is null) return snapshot.Version;
        }
        while (true);
    }
}

// Jellyfin discovers public IScheduledTask implementations from the plugin assembly.
public sealed class ImagePrewarmBackfillTask(IServiceProvider services) : IScheduledTask
{
    public string Name => Plugin.T("Prewarm existing media artwork", "预热已有媒体图片");
    public string Description => Plugin.T(
        "Prewarms existing media artwork into the transcoding directory for registered Android sync profiles.",
        "按 Android 已登记的同步配置，将现有媒体图片预热到转码目录。");
    public string Category => "SaltedDCat Utilities";
    public string Key => "SaltedDCatUtilitiesPrewarmExistingArtwork";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks };
    }

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) =>
        ((ImagePrewarmService)services.GetService(typeof(ImagePrewarmService))!).WarmExistingAsync(progress, cancellationToken);
}
