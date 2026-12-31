using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.PageCache;

// Only the opt-in web adapter unwraps this envelope. It keeps array responses,
// pagination, normal DTO serialization and image tags intact.
internal sealed class PageVersionFilter(VersionIndex index, RevisionPublisher publisher) : IActionFilter, IResultFilter
{
    private static readonly object State = new();

    public void OnActionExecuting(ActionExecutingContext context)
    {
        var http = context.HttpContext;
        if (http.Request.Method != "GET" || http.Request.Query["dcatPageVersion"] != "1"
            || !Guid.TryParse(http.User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty)
            return;

        if (context.ActionArguments.TryGetValue("userId", out var target) && target is Guid id && id != user)
            return;
        http.Items[State] = (user, index.Read(user));
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        var http = context.HttpContext;
        if (http.Items[State] is not ValueTuple<Guid, Revision> start ||
            context.Result is not ObjectResult { Value: not null, StatusCode: null or 200 } result) return;

        IEnumerable<BaseItemDto>? cards = result.Value switch
        {
            BaseItemDto item => [item],
            QueryResult<BaseItemDto> query => query.Items,
            IEnumerable<BaseItemDto> items => items,
            AllThemeMediaResult theme => theme.ThemeSongsResult.Items.Concat(theme.ThemeVideosResult.Items)
                .Concat(theme.SoundtrackSongsResult.Items),
            IEnumerable<RecommendationDto> recommendations => recommendations.SelectMany(group => group.Items),
            QueryFilters or QueryFiltersLegacy => [],
            _ => null
        };
        if (cards == null) return;
        http.Response.Headers.CacheControl = "private, no-store";
        var snapshot = index.Capture(start.Item1, start.Item2, cards);
        if (snapshot == null) return;
        publisher.Observe(start.Item1, http.User.FindFirst("Jellyfin-DeviceId")?.Value, snapshot);
        result.Value = new { PageVersion = snapshot, Data = result.Value };
        result.DeclaredType = result.Value.GetType();
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
    public void OnResultExecuted(ResultExecutedContext context) { }
}
