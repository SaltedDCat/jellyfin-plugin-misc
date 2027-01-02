using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
[assembly: System.Runtime.InteropServices.Guid("e6b3c9d1-4a7f-4c28-9e1d-8b5a2f3c7d91")]

namespace Jellyfin.Plugin.MultiSource;

public enum DefaultSourceMode
{
    PrimaryOnly = 0,
    PriorityOrder = 1,
    LanPrimaryWanPriority = 2
}

public enum WebAssetMode
{
    Auto = 0,
    PreferWeb = 1,
    EmbeddedOnly = 2
}

public sealed class SourceLabelRule
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Priority { get; set; } = 100;
}

public sealed class Configuration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public bool EnableWebUi { get; set; } = true;
    public bool RememberWebSelection { get; set; } = true;
    public WebAssetMode WebAssetMode { get; set; } = WebAssetMode.Auto;
    public string WebAssetOverridePath { get; set; } = "";
    public string Extensions { get; set; } = ".nstrm";
    public string PrimaryLocalLabel { get; set; } = "本地";
    public string PrimaryStrmLabel { get; set; } = "主源";
    public DefaultSourceMode DefaultMode { get; set; } = DefaultSourceMode.PrimaryOnly;
    public bool AllowProbeWhenPrimaryEmpty { get; set; } = false;

    public List<SourceLabelRule> SourceRules { get; set; } =
    [
        new() { Key = "local", DisplayName = "本地", Priority = 10 },
        new() { Key = "115", DisplayName = "115网盘", Priority = 20 },
        new() { Key = "123", DisplayName = "123网盘", Priority = 30 }
    ];
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    public const string PluginGuidString = "e6b3c9d1-4a7f-4c28-9e1d-8b5a2f3c7d91";
    private static Plugin? _instance;

    internal static Configuration Settings => _instance?.Configuration ?? new Configuration();

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => _instance = this;

    internal static bool IsChinese =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string T(string en, string zh) => IsChinese ? zh : en;

    public override string Name => "SaltedDCat Multi Source";
    public override string Description => T(
        "Provides multiple mirror playback sources per video version via .nstrm sidecar files, with a dedicated Source selector in Jellyfin Web.",
        "通过 .nstrm 等伴生文件为同一视频版本提供多播放源（本地/115/123网盘等），在 Web 详情页独立于版本提供播放源选择。");
    public override Guid Id => new(PluginGuidString);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "multi-source",
            DisplayName = Name,
            EmbeddedResourcePath = $"{GetType().Namespace}.config.html",
            EnableInMainMenu = false
        };
    }
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<NstrmIndexService>();
        services.AddHostedService<NstrmIndexHostedService>();
        services.AddTransient<IStartupFilter, MultiSourceStartupFilter>();
        services.AddSingleton<MultiSourceDtoResultFilter>();
        services.PostConfigure<MvcOptions>(options => options.Filters.AddService<MultiSourceDtoResultFilter>());
    }
}
