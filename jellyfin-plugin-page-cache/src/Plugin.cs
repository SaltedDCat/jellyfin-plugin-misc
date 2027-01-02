using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
[assembly: System.Runtime.InteropServices.Guid("835ef711-094b-4d5a-b158-6a294ad0f0c7")]

namespace Jellyfin.Plugin.PageCache;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer)
{
    internal static bool IsChinese =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string T(string en, string zh) => IsChinese ? zh : en;

    public override string Name => "SaltedDCat Page Cache";
    public override string Description => T(
        "Supplies version information for media cards, child lists and user data to the version-aware Jellyfin Web client.",
        "为 Jellyfin Web 提供媒体详情、下级列表及用户数据的版本信息。");
    public override Guid Id => new("835ef711-094b-4d5a-b158-6a294ad0f0c7");
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<VersionIndex>();
        services.AddSingleton<RevisionPublisher>();
        services.AddHostedService(sp => sp.GetRequiredService<RevisionPublisher>());
        services.AddHostedService<ChangeListener>();
        services.AddSingleton<PageVersionFilter>();
        // Run after other filters that augment BaseItemDto in place.
        services.PostConfigure<MvcOptions>(o => o.Filters.AddService<PageVersionFilter>(int.MaxValue));
    }
}
