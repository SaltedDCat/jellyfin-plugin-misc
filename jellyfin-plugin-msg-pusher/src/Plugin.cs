using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.InteropServices.Guid("93e91cb1-730e-475e-a728-395fc271ba79")]

namespace Jellyfin.Plugin.MsgPush;

public sealed class Configuration : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public string Domain { get; set; } = string.Empty;
    public string SendKey { get; set; } = string.Empty;
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    private static Plugin? _instance;
    internal static Configuration Settings => _instance?.Configuration ?? new Configuration { Enabled = false };

    internal static bool IsChinese =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string T(string en, string zh) => IsChinese ? zh : en;

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => _instance = this;
    public override string Name => "SaltedDCat Msg Pusher";
    public override string Description => T(
        "Sends new dashboard alerts via ServerChan Max.",
        "将仪表盘新增警告推送到 Server酱 Max。");
    public override Guid Id => new("93e91cb1-730e-475e-a728-395fc271ba79");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "msg-pusher",
            DisplayName = Name,
            EmbeddedResourcePath = $"{GetType().Namespace}.config.html"
        };
    }
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddHttpClient("MsgPush", client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddHostedService<AlertService>();
    }
}
