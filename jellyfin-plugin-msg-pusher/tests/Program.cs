using System.Text.Json;
using Jellyfin.Plugin.MsgPush;

var config = new Configuration { SendKey = "scx-123-abcdefghijklmnopqrstuvwx" };
if (AlertService.ShouldSend(config, Guid.Empty)) throw new Exception("Disabled");
config.Enabled = true;
if (!AlertService.ShouldSend(config, Guid.Empty)) throw new Exception("System event");
if (AlertService.ShouldSend(config, Guid.NewGuid())) throw new Exception("User activity");
var endpoint = AlertService.ResolveEndpoint(config.SendKey, config.Domain)!;
foreach (var domain in new[] { "123.max.ft07.com", "https://123.max.ft07.com/", "https://123.max.ft07.com/v1/send" })
    if (AlertService.ResolveEndpoint(config.SendKey, domain) != endpoint) throw new Exception(domain);
foreach (var domain in new[] { "124.max.ft07.com", "http://123.max.ft07.com", "123.max.ft07.com.example", "123.max.ft07.com@localhost" })
    if (AlertService.ResolveEndpoint(config.SendKey, domain) != null) throw new Exception(domain);
using var request = AlertService.CreateRequest(endpoint, config.SendKey, "StrmTool 已安装", DateTime.UtcNow);
if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://123.max.ft07.com/v1/send" ||
    request.Headers.Authorization?.ToString() != "Bearer " + config.SendKey) throw new Exception("Request");
var body = await request.Content!.ReadAsStringAsync();
using var document = JsonDocument.Parse(body);
if (document.RootElement.GetProperty("title").GetString() != "Jellyfin · StrmTool 已安装" ||
    body.Contains(config.SendKey)) throw new Exception("Payload");
config.SendKey = "scx-123.example-abcdefghijklmnopqrstuvwx";
if (AlertService.ShouldSend(config, Guid.Empty)) throw new Exception("Invalid key");

using var handler = new TestHandler();
var controller = new MsgPushController(handler);
if ((await controller.Test(new(config.SendKey), default)).Success || handler.Calls != 0)
    throw new Exception("Invalid key sent");
if ((await controller.Test(new("scx-123-abcdefghijklmnopqrstuvwx", "124.max.ft07.com"), default)).Success || handler.Calls != 0)
    throw new Exception("Mismatched domain sent");
foreach (var (status, json, success, expected) in new[]
{
    (200, """{"message_id":"401"}""", true, "401"),
    (200, """{"pushid":"402"}""", true, "402"),
    (200, "{}", false, "消息 ID"),
    (200, "invalid", false, "格式异常"),
    (401, "", false, "无效"),
    (403, "", false, "权限"),
    (429, "", false, "限制"),
    (503, "", false, "503")
})
{
    handler.Status = status;
    handler.Body = json;
    var result = await controller.Test(new("scx-123-abcdefghijklmnopqrstuvwx", "123.max.ft07.com"), default);
    if (result.Success != success || !result.Message.Contains(expected)) throw new Exception(result.Message);
}
Console.WriteLine("msg-pusher tests passed");

sealed class TestHandler : HttpMessageHandler, IHttpClientFactory
{
    public int Calls { get; private set; }
    public int Status { get; set; }
    public string Body { get; set; } = "";
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)Status)
        {
            Content = new StringContent(Body)
        });
    }
}
