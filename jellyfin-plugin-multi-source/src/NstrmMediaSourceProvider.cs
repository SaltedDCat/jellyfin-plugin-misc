using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MultiSource;

public sealed class NstrmMediaSourceProvider(
    NstrmIndexService index,
    ILibraryManager library,
    IServiceProvider serviceProvider,
    ILogger<NstrmMediaSourceProvider> logger) : IMediaSourceProvider
{
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        var config = Plugin.Settings;
        if (!config.Enabled || item is not Video)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
        }

        IMediaSourceManager? mediaSourceManager;
        try
        {
            mediaSourceManager = serviceProvider.GetService<IMediaSourceManager>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MultiSource 无法获取 IMediaSourceManager");
            return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
        }

        if (mediaSourceManager is null)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
        }

        var staticSources = mediaSourceManager.GetStaticMediaSources(item, enablePathSubstitution: false, user: null);
        if (staticSources is null || staticSources.Count == 0)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
        }

        var results = new List<MediaSourceInfo>();
        foreach (var baseSource in staticSources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!Guid.TryParse(baseSource.Id, out var versionId))
            {
                continue;
            }

            var versionItem = versionId == item.Id ? item : library.GetItemById(versionId);
            if (versionItem is not Video)
            {
                continue;
            }

            index.RefreshDirectoryIfStale(versionItem, config);
            var mirrors = index.GetMirrorsForVersion(versionId);
            if (mirrors.Count == 0)
            {
                continue;
            }

            foreach (var mirror in mirrors)
            {
                results.Add(CloneMediaSource(baseSource, mirror, config));
            }
        }

        return Task.FromResult<IEnumerable<MediaSourceInfo>>(results);
    }

    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
        => throw new NotSupportedException("SaltedDCat Multi Source mirror entries do not require live-stream opening.");

    internal static MediaSourceInfo CloneMediaSource(MediaSourceInfo baseSource, MirrorSourceEntry mirror, Configuration config)
    {
        var clonedStreams = CloneMediaStreams(baseSource.MediaStreams);
        var clonedAttachments = CloneMediaAttachments(baseSource.MediaAttachments);
        string[] clonedFormats = baseSource.Formats is null ? [] : [.. baseSource.Formats];

        var name = string.IsNullOrWhiteSpace(baseSource.Name)
            ? mirror.DisplayName
            : $"{baseSource.Name} · {mirror.DisplayName}";

        return new MediaSourceInfo
        {
            Id = mirror.SourceId,
            Name = name,
            Path = mirror.TargetUrl,
            Protocol = mirror.Protocol,
            IsRemote = mirror.IsRemote,
            Type = MediaSourceType.Default,
            Container = baseSource.Container,
            Size = baseSource.Size,
            RunTimeTicks = baseSource.RunTimeTicks,
            Bitrate = baseSource.Bitrate,
            Timestamp = baseSource.Timestamp,
            VideoType = baseSource.VideoType,
            IsoType = baseSource.IsoType,
            Video3DFormat = baseSource.Video3DFormat,
            ETag = baseSource.ETag,
            DefaultAudioStreamIndex = baseSource.DefaultAudioStreamIndex,
            DefaultSubtitleStreamIndex = baseSource.DefaultSubtitleStreamIndex,
            AnalyzeDurationMs = baseSource.AnalyzeDurationMs,
            ReadAtNativeFramerate = baseSource.ReadAtNativeFramerate,
            IgnoreDts = baseSource.IgnoreDts,
            IgnoreIndex = baseSource.IgnoreIndex,
            GenPtsInput = baseSource.GenPtsInput,
            IsInfiniteStream = baseSource.IsInfiniteStream,
            Formats = clonedFormats,
            MediaStreams = clonedStreams,
            MediaAttachments = clonedAttachments,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = config.AllowProbeWhenPrimaryEmpty && clonedStreams.Count == 0,
            RequiredHttpHeaders = new Dictionary<string, string>(mirror.Headers, StringComparer.OrdinalIgnoreCase),
            RequiresOpening = false,
            RequiresClosing = false,
            LiveStreamId = null,
            OpenToken = null,
            TranscodingUrl = null
        };
    }

    private static List<MediaStream> CloneMediaStreams(IReadOnlyList<MediaStream>? source)
    {
        if (source is null || source.Count == 0)
        {
            return [];
        }

        var list = new List<MediaStream>(source.Count);
        foreach (var s in source)
        {
            list.Add(new MediaStream
            {
                Codec = s.Codec,
                CodecTag = s.CodecTag,
                Language = s.Language,
                ColorRange = s.ColorRange,
                ColorSpace = s.ColorSpace,
                ColorTransfer = s.ColorTransfer,
                ColorPrimaries = s.ColorPrimaries,
                DvVersionMajor = s.DvVersionMajor,
                DvVersionMinor = s.DvVersionMinor,
                DvProfile = s.DvProfile,
                DvLevel = s.DvLevel,
                RpuPresentFlag = s.RpuPresentFlag,
                ElPresentFlag = s.ElPresentFlag,
                BlPresentFlag = s.BlPresentFlag,
                DvBlSignalCompatibilityId = s.DvBlSignalCompatibilityId,
                Rotation = s.Rotation,
                Comment = s.Comment,
                TimeBase = s.TimeBase,
                CodecTimeBase = s.CodecTimeBase,
                Title = s.Title,
                NalLengthSize = s.NalLengthSize,
                IsInterlaced = s.IsInterlaced,
                IsAVC = s.IsAVC,
                ChannelLayout = s.ChannelLayout,
                BitRate = s.BitRate,
                BitDepth = s.BitDepth,
                RefFrames = s.RefFrames,
                PacketLength = s.PacketLength,
                Channels = s.Channels,
                SampleRate = s.SampleRate,
                IsDefault = s.IsDefault,
                IsForced = s.IsForced,
                IsHearingImpaired = s.IsHearingImpaired,
                Height = s.Height,
                Width = s.Width,
                AverageFrameRate = s.AverageFrameRate,
                RealFrameRate = s.RealFrameRate,
                Profile = s.Profile,
                Type = s.Type,
                AspectRatio = s.AspectRatio,
                Index = s.Index,
                Score = s.Score,
                IsExternal = s.IsExternal,
                DeliveryMethod = null,
                DeliveryUrl = null,
                IsExternalUrl = false,
                SupportsExternalStream = s.SupportsExternalStream,
                Path = s.Path,
                PixelFormat = s.PixelFormat,
                Level = s.Level,
                IsAnamorphic = s.IsAnamorphic
            });
        }

        return list;
    }

    private static List<MediaAttachment> CloneMediaAttachments(IReadOnlyList<MediaAttachment>? source)
    {
        if (source is null || source.Count == 0)
        {
            return [];
        }

        var list = new List<MediaAttachment>(source.Count);
        foreach (var a in source)
        {
            list.Add(new MediaAttachment
            {
                Codec = a.Codec,
                CodecTag = a.CodecTag,
                Comment = a.Comment,
                Index = a.Index,
                FileName = a.FileName,
                MimeType = a.MimeType,
                DeliveryUrl = null
            });
        }

        return list;
    }
}
