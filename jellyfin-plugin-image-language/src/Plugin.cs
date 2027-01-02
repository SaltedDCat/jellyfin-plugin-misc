using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
[assembly: System.Runtime.InteropServices.Guid("f4b8c2d1-6e3a-49f5-8b1d-7a9e3c5f2d84")]

namespace Jellyfin.Plugin.ImageLanguage;

public sealed class ImageTypeLanguageOverride
{
    public string ImageType { get; set; } = string.Empty;
    public string Languages { get; set; } = string.Empty;
}

public sealed class LibraryImageLanguageRule
{
    public string LibraryId { get; set; } = string.Empty;
    public string LibraryName { get; set; } = string.Empty;
    public string DefaultLanguages { get; set; } = string.Empty;
    public List<ImageTypeLanguageOverride> ImageTypeOverrides { get; set; } = [];
}

public sealed class Configuration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public bool ApplyToManualSearch { get; set; } = true;
    public List<LibraryImageLanguageRule> LibraryRules { get; set; } = [];
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    public const string PluginGuidString = "f4b8c2d1-6e3a-49f5-8b1d-7a9e3c5f2d84";
    private static Plugin? _instance;

    internal static Configuration Settings => _instance?.Configuration ?? new Configuration();

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        _instance = this;
    }

    internal static bool IsChinese =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static string T(string en, string zh) => IsChinese ? zh : en;

    public override Guid Id => new(PluginGuidString);
    public override string Name => "SaltedDCat Image Language";
    public override string Description => T(
        "Configures preferred remote image languages per library, with original language and per-image-type overrides.",
        "为每个媒体库单独配置远程图片优先语言，支持原语言占位符及按图片类型覆盖。");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "image-language",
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
        DecorateSingleton<IProviderManager, ImageLanguageProviderManager>(services);
    }

    internal static void DecorateSingleton<TService, TDecorator>(IServiceCollection services)
        where TService : class
        where TDecorator : class, TService
    {
        var index = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(TService))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            throw new InvalidOperationException($"Service registration for {typeof(TService).FullName} was not found.");
        }

        var descriptor = services[index];
        if (descriptor.IsKeyedService)
        {
            throw new NotSupportedException($"Keyed service registration for {typeof(TService).FullName} is not supported.");
        }

        object CreateInner(IServiceProvider provider)
        {
            if (descriptor.ImplementationInstance is not null)
            {
                return descriptor.ImplementationInstance;
            }

            if (descriptor.ImplementationFactory is not null)
            {
                return descriptor.ImplementationFactory(provider);
            }

            if (descriptor.ImplementationType is not null)
            {
                return ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType);
            }

            throw new InvalidOperationException($"Unable to instantiate inner service for {typeof(TService).FullName}.");
        }

        services[index] = ServiceDescriptor.Singleton<TService>(provider =>
        {
            var inner = (TService)CreateInner(provider);
            return ActivatorUtilities.CreateInstance<TDecorator>(provider, inner);
        });
    }
}
