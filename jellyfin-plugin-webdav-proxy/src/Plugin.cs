using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
[assembly: System.Runtime.InteropServices.Guid("c8e4b7a2-53f1-4d96-9e2b-7a1c6f48d305")]

namespace Jellyfin.Plugin.WebDavProxy;

public sealed class Configuration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;
    public List<ProxyRoute> Routes { get; set; } = [];
}

public sealed class ProxyRoute
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string UpstreamUrl { get; set; } = "";
    public bool ManagedCredentials { get; set; } = false;
    public string ProxyUsername { get; set; } = "";
    public string ProxyPassword { get; set; } = "";
    public string UpstreamUsername { get; set; } = "";
    public string UpstreamPassword { get; set; } = "";
    public bool RewritePropfindHref { get; set; } = true;
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    private static Plugin? _instance;
    internal static Configuration Settings => _instance?.Configuration ?? new Configuration();

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => _instance = this;

    internal static bool IsChinese =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string T(string en, string zh) => IsChinese ? zh : en;

    public override string Name => "SaltedDCat WebDAV Proxy";
    public override string Description => T(
        "Reverse-proxies WebDAV under a same-origin Jellyfin path to eliminate repeated cross-origin CORS preflights, supporting managed credentials (Mode C), same-origin redirect handling, PROPFIND path rewriting, and full WebDAV methods.",
        "在 Jellyfin 同源路径下反向代理 WebDAV，消除跨域重复 CORS preflight，支持凭据托管（方式 C）、同域重定向处理、PROPFIND 路径改写与完整 WebDAV 方法。");
    public override Guid Id => new("c8e4b7a2-53f1-4d96-9e2b-7a1c6f48d305");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "webdav-proxy",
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
        services.AddSingleton<WebDavProxyService>();
        services.AddTransient<IStartupFilter, WebDavProxyStartupFilter>();
    }
}
