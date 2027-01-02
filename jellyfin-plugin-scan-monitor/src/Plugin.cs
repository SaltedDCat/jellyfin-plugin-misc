using Microsoft.AspNetCore.Hosting;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
[assembly: System.Runtime.InteropServices.Guid("4f8a2c6e-91b5-4d3a-8c7e-2e5b9a1f6d30")]

namespace Jellyfin.Plugin.ScanMonitor;

public sealed class Configuration : BasePluginConfiguration
{
    public int MaxEntries { get; set; } = 2000;
    public bool CaptureLogs { get; set; } = true;
    public bool ShowAvatarProgress { get; set; } = true;
    public bool IncludeUnchanged { get; set; } = false;
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    private static Plugin? _instance;
    internal static Configuration Settings => _instance?.Configuration ?? new Configuration();

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => _instance = this;

    internal static bool IsChinese =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string T(string en, string zh) => IsChinese ? zh : en;

    public override string Name => "SaltedDCat Scan Monitor";
    public override string Description => T(
        "Monitors library scans, metadata refreshes, and Trickplay generation in real time.",
        "实时展示媒体库扫描与手动刷新期间处理的文件、进度、结果与告警日志。");
    public override Guid Id => new("4f8a2c6e-91b5-4d3a-8c7e-2e5b9a1f6d30");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "scan-monitor",
            DisplayName = "Scan Monitor",
            EmbeddedResourcePath = $"{GetType().Namespace}.config.html",
            EnableInMainMenu = true
        };
    }
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<ScanStateStore>();
        services.AddTransient<IStartupFilter, AvatarProgressWeb>();
        services.AddSingleton<ILoggerProvider, ScanLogProvider>();
        services.AddHostedService<ScanMonitorService>();
    }
}
