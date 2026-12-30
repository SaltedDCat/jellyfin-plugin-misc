using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.MultiSource;

internal sealed class MultiSourceDtoResultFilter(NstrmIndexService index) : IResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (!Plugin.Settings.Enabled || context.Result is not ObjectResult { Value: not null } objectResult)
        {
            return;
        }

        AugmentResultValue(objectResult.Value, index);
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    internal static void AugmentResultValue(object value, NstrmIndexService index)
    {
        switch (value)
        {
            case BaseItemDto dto:
                AugmentTrickplay(dto, index);
                break;
            case QueryResult<BaseItemDto> { Items: not null } queryResult:
                foreach (var dto in queryResult.Items)
                {
                    if (dto is not null)
                    {
                        AugmentTrickplay(dto, index);
                    }
                }
                break;
            case IEnumerable<BaseItemDto> items:
                foreach (var dto in items)
                {
                    if (dto is not null)
                    {
                        AugmentTrickplay(dto, index);
                    }
                }
                break;
        }
    }

    internal static void AugmentTrickplay(BaseItemDto dto, NstrmIndexService index)
    {
        var trickplay = dto.Trickplay;
        if (trickplay is not { Count: > 0 })
        {
            return;
        }

        List<(string SourceId, Dictionary<int, TrickplayInfoDto> Resolutions)>? additions = null;
        foreach (var (sourceKey, resolutions) in trickplay)
        {
            if (resolutions is not { Count: > 0 } || !Guid.TryParse(sourceKey, out var ownerVersionId))
            {
                continue;
            }

            var mirrors = index.GetMirrorsForVersion(ownerVersionId);
            if (mirrors.Count == 0)
            {
                continue;
            }

            foreach (var mirror in mirrors)
            {
                if (trickplay.ContainsKey(mirror.SourceId))
                {
                    continue;
                }

                additions ??= [];
                additions.Add((mirror.SourceId, resolutions));
            }
        }

        if (additions is null)
        {
            return;
        }

        var merged = new Dictionary<string, Dictionary<int, TrickplayInfoDto>>(trickplay, StringComparer.Ordinal);
        foreach (var (sourceId, resolutions) in additions)
        {
            merged.TryAdd(sourceId, resolutions);
        }

        dto.Trickplay = merged;
    }
}
