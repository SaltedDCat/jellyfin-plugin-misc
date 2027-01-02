using Jellyfin.Data.Events;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MediaBrowser.Model.Activity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]

namespace Jellyfin.Plugin.MsgPush;

internal sealed class AlertService(IActivityManager activity, IHttpClientFactory clients, ILogger<AlertService> logger)
    : BackgroundService
{
    private readonly Channel<(string Key, string Name, DateTime Date)> _queue =
        Channel.CreateBounded<(string, string, DateTime)>(128);

    internal static bool ShouldSend(Configuration config, Guid? userId) =>
        config.Enabled && userId.GetValueOrDefault() == Guid.Empty && ResolveEndpoint(config.SendKey, config.Domain) != null;

    internal static bool IsValidKey(string? key) =>
        Regex.IsMatch(key ?? "", @"\Ascx-[0-9]{1,63}-[a-zA-Z0-9]{24}\z");

    internal static Uri? ResolveEndpoint(string key, string? domain)
    {
        if (!IsValidKey(key)) return null;
        var expected = $"{key.Split('-')[1]}.max.ft07.com";
        var host = domain?.Trim() ?? "";
        if (host.Length == 0) host = expected;
        else
        {
            var match = Regex.Match(host, @"\A(?:https://)?([0-9]+\.max\.ft07\.com)(?:/v1/send|/)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success || !string.Equals(match.Groups[1].Value, expected, StringComparison.OrdinalIgnoreCase))
                return null;
            host = match.Groups[1].Value;
        }

        return new Uri($"https://{host}/v1/send");
    }

    internal static HttpRequestMessage CreateRequest(Uri endpoint, string key, string name, DateTime date)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                title = $"Jellyfin · {name}",
                desp = Plugin.IsChinese
                    ? $"事件时间：{date.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}"
                    : $"Event time: {date.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}"
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private void OnEntry(object? sender, GenericEventArgs<ActivityLogEntry> args)
    {
        var entry = args.Argument;
        var config = Plugin.Settings;
        if (ShouldSend(config, entry.UserId) && !_queue.Writer.TryWrite((config.SendKey, entry.Name, entry.Date)))
            logger.LogWarning("ServerChan Max queue full, alert dropped");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        activity.EntryCreated += OnEntry;
        try
        {
            await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                var config = Plugin.Settings;
                if (!config.Enabled || config.SendKey != alert.Key) continue;
                var endpoint = ResolveEndpoint(alert.Key, config.Domain);
                if (endpoint is null) continue;
                try
                {
                    using var client = clients.CreateClient("MsgPush");
                    using var request = CreateRequest(endpoint, alert.Key, alert.Name, alert.Date);
                    using var response = await client.SendAsync(request, stoppingToken);
                    if (!response.IsSuccessStatusCode)
                        logger.LogWarning("ServerChan Max returned HTTP {Status}", (int)response.StatusCode);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogWarning("ServerChan Max send failed ({Error})", ex.GetType().Name);
                }
            }
        }
        finally
        {
            activity.EntryCreated -= OnEntry;
        }
    }
}
