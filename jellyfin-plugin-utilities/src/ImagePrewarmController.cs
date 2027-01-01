using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NoPersonAvatar;

public sealed record ImagePrewarmRequest(Guid Id, ImageType Type, int Index, string Tag, int Quality,
    int? FillWidth, int? FillHeight, int? MaxWidth, int? Height);

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Utilities/ImageSync/Prewarm")]
public sealed class ImagePrewarmController(ILibraryManager library, IImageProcessor processor) : ControllerBase
{
    // Match Jellyfin's format negotiation for the Android sync worker's Accept header.
    internal static readonly ImageFormat[] AndroidFormats =
        [ImageFormat.Webp, ImageFormat.Jpg, ImageFormat.Png, ImageFormat.Gif];

    [HttpPost]
    public async Task<IActionResult> Prewarm([FromBody] ImagePrewarmRequest[] requests, CancellationToken cancellationToken)
    {
        if (!Plugin.Settings.ImageSyncEnabled) return Forbid();
        if (requests.Length is < 1 or > 128 || requests.Any(request => !Valid(request)))
            return BadRequest("Expected 1–128 supported artwork variants.");

        var cache = (PrewarmedImageProcessor)processor;
        var staged = 0;
        var skipped = 0;
        foreach (var request in requests.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await cache.StageAsync(library, request, cancellationToken).ConfigureAwait(false)) staged++;
            else skipped++;
        }

        return Ok(new { Staged = staged, Skipped = skipped });
    }

    [HttpGet("Status")]
    public IActionResult Status()
    {
        var stats = ((PrewarmedImageProcessor)processor).Stats();
        return Ok(new { Enabled = ImagePrewarmService.Enabled, stats.Files, stats.Bytes, LastUpdatedUtc = stats.Updated });
    }

    internal static bool Valid(ImagePrewarmRequest? request)
    {
        if (request is null || request.Id == Guid.Empty || string.IsNullOrWhiteSpace(request.Tag) ||
            request.Tag.Length > 128 || request.Index < 0 || request.Quality is < 1 or > 100 ||
            (request.Type != ImageType.Backdrop && request.Index != 0))
            return false;

        if (request.Type is not (ImageType.Primary or ImageType.Thumb or ImageType.Banner or ImageType.Logo or ImageType.Backdrop))
            return false;

        static bool Dimension(int? value) => value is >= 1 and <= 8192;

        return request switch
        {
            { Height: not null, FillWidth: null, FillHeight: null, MaxWidth: null } => Dimension(request.Height),
            { Height: null, FillWidth: null, FillHeight: null, MaxWidth: not null } => Dimension(request.MaxWidth),
            { Height: null, FillWidth: not null, FillHeight: not null, MaxWidth: null } =>
                Dimension(request.FillWidth) && Dimension(request.FillHeight),
            _ => false,
        };
    }
}

internal sealed class PrewarmedImageProcessor(
    IImageProcessor inner, IServerApplicationPaths paths, IServerConfigurationManager configuration) : IImageProcessor, IDisposable
{
    private const string CacheDirectory = "utilities-image-sync";
    private static readonly (string Extension, string Mime)[] Formats =
        [(".webp", "image/webp"), (".jpg", "image/jpeg"), (".png", "image/png"), (".gif", "image/gif")];

    private readonly SemaphoreSlim _prewarmLimit = new(2);

    public Task<(string Path, string? MimeType, DateTime DateModified)> ProcessImage(ImageProcessingOptions options)
    {
        if (Plugin.Settings.ImageSyncEnabled && StagePath(options) is { } path && Find(path) is { } staged)
            return Task.FromResult<(string, string?, DateTime)>(staged);
        return inner.ProcessImage(options);
    }

    internal Task<bool> StageAsync(ILibraryManager library, ImagePrewarmRequest request, CancellationToken cancellationToken)
    {
        var item = library.GetItemById(request.Id);
        var image = item?.GetImageInfo(request.Type, request.Index);
        if (item is null || Array.IndexOf(ImageCatalog.Types, item.GetBaseItemKind()) < 0 ||
            image is null || !image.IsLocalFile ||
            !string.Equals(inner.GetImageCacheTag(item, image), request.Tag, StringComparison.Ordinal))
            return Task.FromResult(false);

        return PrewarmAsync(new ImageProcessingOptions
        {
            Item = item,
            ItemId = request.Id,
            Image = image,
            ImageIndex = request.Index,
            Quality = request.Quality,
            FillWidth = request.FillWidth,
            FillHeight = request.FillHeight,
            MaxWidth = request.MaxWidth,
            Height = request.Height,
            SupportedOutputFormats = ImagePrewarmController.AndroidFormats,
        }, cancellationToken);
    }

    internal (int Files, long Bytes, DateTime? Updated) Stats()
    {
        int count = 0;
        long bytes = 0;
        DateTime? updated = null;
        var root = GetStageRoot();
        if (!Directory.Exists(root)) return (count, bytes, updated);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                if (!Formats.Any(format => format.Extension == file.Extension) || !file.Exists) continue;
                try
                {
                    bytes += file.Length;
                    count++;
                    if (updated is null || file.LastWriteTimeUtc > updated) updated = file.LastWriteTimeUtc;
                }
                catch (FileNotFoundException)
                {
                    // The transcoding cleanup can remove a staged file during enumeration.
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // The transcoding cleanup can also remove empty staging directories.
        }

        return (count, bytes, updated);
    }

    private async Task<bool> PrewarmAsync(ImageProcessingOptions options, CancellationToken cancellationToken)
    {
        var transcodePath = configuration.GetTranscodePath();
        if (StagePath(options, transcodePath) is not { } destination) return false;
        await _prewarmLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Find(destination) is not null) return true;
            cancellationToken.ThrowIfCancellationRequested();
            var (source, mime, _) = await inner.ProcessImage(options).ConfigureAwait(false);
            var extension = Array.Find(Formats, entry => entry.Mime == mime).Extension;
            // The native processor can return an original image. Only stage derivatives it produced.
            var resized = Path.Combine(paths.ImageCachePath, "resized-images");
            if (extension is null || !Path.GetFullPath(source).StartsWith(
                    Path.GetFullPath(resized) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !File.Exists(source))
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await using (var input = File.OpenRead(source))
                await using (var output = File.Create(temporary))
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination + extension, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            return true;
        }
        finally
        {
            _prewarmLimit.Release();
        }
    }

    private string? StagePath(ImageProcessingOptions options, string? transcodePath = null)
    {
        if (options.Item is null || Array.IndexOf(ImageCatalog.Types, options.Item.GetBaseItemKind()) < 0 ||
            !options.Image.IsLocalFile || options.Width.HasValue || options.MaxHeight.HasValue ||
            !options.SupportedOutputFormats.SequenceEqual(ImagePrewarmController.AndroidFormats) ||
            !(options.Height.HasValue || options.MaxWidth.HasValue || options.FillWidth.HasValue) ||
            options.PercentPlayed != 0 || options.UnplayedCount.HasValue || options.Blur.HasValue ||
            !string.IsNullOrEmpty(options.BackgroundColor) || !string.IsNullOrEmpty(options.ForegroundLayer))
            return null;

        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            options.Image.Path,
            options.Image.DateModified,
            SourceWidth = options.Image.Width,
            SourceHeight = options.Image.Height,
            options.Height,
            options.MaxWidth,
            options.FillWidth,
            options.FillHeight,
            options.Quality,
            options.SupportedOutputFormats,
            options.RequiresAutoOrientation,
        });
        var key = Convert.ToHexStringLower(SHA256.HashData(data));
        return Path.Combine(GetStageRoot(transcodePath), key[..2], key);
    }

    private string GetStageRoot(string? transcodePath = null)
    {
        transcodePath ??= configuration.GetEncodingOptions().TranscodingTempPath;
        if (string.IsNullOrEmpty(transcodePath))
            transcodePath = Path.Combine(configuration.CommonApplicationPaths.CachePath, "transcodes");
        return Path.Combine(transcodePath, CacheDirectory);
    }

    private static (string Path, string Mime, DateTime DateModified)? Find(string destination)
    {
        foreach (var (extension, mime) in Formats)
        {
            var file = new FileInfo(destination + extension);
            if (file.Exists && file.Length > 0) return (file.FullName, mime, file.LastWriteTimeUtc);
        }

        return null;
    }

    public IReadOnlyCollection<string> SupportedInputFormats => inner.SupportedInputFormats;
    public bool SupportsImageCollageCreation => inner.SupportsImageCollageCreation;
    public ImageDimensions GetImageDimensions(string path) => inner.GetImageDimensions(path);
    public ImageDimensions GetImageDimensions(BaseItem item, ItemImageInfo info) => inner.GetImageDimensions(item, info);
    public string GetImageBlurHash(string path) => inner.GetImageBlurHash(path);
    public string GetImageBlurHash(string path, ImageDimensions dimensions) => inner.GetImageBlurHash(path, dimensions);
    public string? GetImageCacheTag(string itemPath, DateTime modified) => inner.GetImageCacheTag(itemPath, modified);
    public string? GetImageCacheTag(BaseItemDto item, ChapterInfo image) => inner.GetImageCacheTag(item, image);
    public string GetImageCacheTag(BaseItem item, ItemImageInfo image) => inner.GetImageCacheTag(item, image);
    public string GetImageCacheTag(BaseItemDto item, ItemImageInfo image) => inner.GetImageCacheTag(item, image);
    public string? GetImageCacheTag(BaseItem item, ChapterInfo chapter) => inner.GetImageCacheTag(item, chapter);
    public string? GetImageCacheTag(User user) => inner.GetImageCacheTag(user);
    public IReadOnlyCollection<ImageFormat> GetSupportedImageOutputFormats() => inner.GetSupportedImageOutputFormats();
    public void CreateImageCollage(ImageCollageOptions options, string? library) => inner.CreateImageCollage(options, library);

    public void Dispose()
    {
        _prewarmLimit.Dispose();
        (inner as IDisposable)?.Dispose();
    }
}
