using System.Text;
using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ScanMonitor;

[ApiController, Authorize(Policy = Policies.RequiresElevation), Route("ScanMonitor")]
public sealed class ScanMonitorController(ScanStateStore store) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    [HttpGet("AvatarProgress")]
    [ResponseCache(NoStore = true)]
    public IActionResult GetAvatarProgress()
    {
        var task = store.GetScanTask();
        var enabled = Plugin.Settings.ShowAvatarProgress;
        var running = enabled && task.IsScanRunning;
        return new JsonResult(new { enabled, running, progress = running ? task.Progress : null }, JsonOptions);
    }

    [HttpGet("Snapshot")]
    public IActionResult GetSnapshot(
        [FromQuery] string? kind = null,
        [FromQuery] string? library = null,
        [FromQuery] string? search = null,
        [FromQuery] int limit = 300,
        [FromQuery] long afterSeq = 0)
    {
        var snapshot = store.GetSnapshot(kind, library, search, limit, afterSeq);
        return Content(JsonSerializer.Serialize(snapshot, JsonOptions), "application/json; charset=utf-8");
    }

    [HttpPost("Clear")]
    public IActionResult Clear()
    {
        store.Clear();
        return NoContent();
    }

    [HttpGet("Events")]
    public async Task Events(CancellationToken cancellationToken)
    {
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Append("X-Accel-Buffering", "no");

        var initial = store.GetSnapshot(limit: 300);
        await WriteEventAsync("snapshot", JsonSerializer.Serialize(initial, JsonOptions), cancellationToken);

        var (subscriptionId, reader) = store.OpenSubscription();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                heartbeatCts.CancelAfter(HeartbeatInterval);
                bool hasData;
                try
                {
                    hasData = await reader.WaitToReadAsync(heartbeatCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await Response.WriteAsync(": keepalive\n\n", Encoding.UTF8, cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                if (!hasData)
                {
                    break;
                }

                while (reader.TryRead(out var message))
                {
                    await WriteEventAsync(message.EventType, message.DataJson, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            store.CloseSubscription(subscriptionId);
        }
    }

    private async Task WriteEventAsync(string eventType, string dataJson, CancellationToken cancellationToken)
    {
        await Response.WriteAsync($"event: {eventType}\ndata: {dataJson}\n\n", Encoding.UTF8, cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }
}
