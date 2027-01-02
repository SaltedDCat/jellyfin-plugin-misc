using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.MsgPush;

[ApiController, Authorize(Policy = Policies.RequiresElevation), Route("MsgPush")]
public sealed class MsgPushController(IHttpClientFactory clients) : ControllerBase
{
    public sealed record TestRequest(string SendKey, string? Domain = null);
    public sealed record TestResult(bool Success, string Message);

    [HttpPost("Test")]
    public async Task<TestResult> Test([FromBody] TestRequest input, CancellationToken cancellationToken)
    {
        var key = input.SendKey?.Trim();
        if (key is null || !AlertService.IsValidKey(key))
            return new(false, Plugin.T(
                "Invalid SendKey format. Please check and try again.",
                "SendKey 格式错误，请检查后重试。"));

        var endpoint = AlertService.ResolveEndpoint(key, input.Domain);
        if (endpoint is null)
            return new(false, Plugin.T(
                "Enter the ServerChan Max domain matching your SendKey UID, or leave blank for auto-detection.",
                "请填写与 SendKey 的 UID 一致的 Server酱 Max 域名，或留空自动识别。"));

        try
        {
            using var client = clients.CreateClient("MsgPush");
            using var request = AlertService.CreateRequest(
                endpoint,
                key,
                Plugin.T("SaltedDCat Msg Pusher Test Push", "SaltedDCat Msg Pusher 测试推送"),
                DateTime.UtcNow);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new(false, (int)response.StatusCode switch
                {
                    401 => Plugin.T("Invalid or deleted SendKey (401).", "SendKey 无效或已删除（401）。"),
                    403 => Plugin.T("Access denied. Check your key status and account permissions (403).", "访问被拒绝，请检查密钥状态和账号权限（403）。"),
                    429 => Plugin.T("Rate limit reached. Please try again later (429).", "已触发发送限制，请稍后重试（429）。"),
                    var status => Plugin.T($"ServerChan Max returned HTTP {status}.", $"Server酱 Max 返回 HTTP {status}。")
                });
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                (root.TryGetProperty("message_id", out var id) || root.TryGetProperty("pushid", out id)) &&
                id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } value &&
                value.All(char.IsAsciiDigit))
                return new(true, Plugin.T(
                    $"Accepted by ServerChan Max (message ID: {value}). Please verify delivery on your device.",
                    $"Server酱 Max 已受理，消息 ID 为 {value}。请在接收端确认送达。"));

            return new(false, Plugin.T(
                "Response is missing a valid message ID. Check the ServerChan Max console.",
                "响应缺少有效的消息 ID，请在 Server酱 Max 控制台确认。"));
        }
        catch (JsonException)
        {
            return new(false, Plugin.T(
                "Invalid response format. Check the ServerChan Max console.",
                "响应格式异常，请在 Server酱 Max 控制台确认。"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, Plugin.T(
                "Request timed out. Check the server network connection.",
                "请求超时，请检查服务器网络。"));
        }
        catch (HttpRequestException)
        {
            return new(false, Plugin.T(
                "Failed to connect to ServerChan Max. Check the server network connection.",
                "连接 Server酱 Max 失败，请检查服务器网络。"));
        }
    }
}
