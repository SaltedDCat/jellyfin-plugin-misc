using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.BaseItemManager;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
[assembly: System.Runtime.InteropServices.Guid("7c4e9a12-3b85-4f6d-a12c-9e4d5f8b2a10")]

namespace Jellyfin.Plugin.NoPersonAvatar;

public sealed class Configuration : BasePluginConfiguration
{
    public bool ImagePrewarmEnabled { get; set; } = true;
    public bool ImageSyncEnabled { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    public const string PluginGuidString = "7c4e9a12-3b85-4f6d-a12c-9e4d5f8b2a10";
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
    public override string Name => "SaltedDCat Utilities";
    public override string Description => T(
        "Provides incremental media artwork sync and person avatar blocking and cleanup.",
        "提供媒体图片增量同步、演职员头像拦截与清理功能。");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "no-person-avatar",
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
        DecorateSingleton<IBaseItemManager, NoPersonAvatarBaseItemManager>(services);
        DecorateSingleton<IProviderManager, NoPersonAvatarProviderManager>(services);
        DecorateSingleton<IImageProcessor, PrewarmedImageProcessor>(services);
        services.AddMemoryCache();
        services.AddSingleton<ImageJournal>();
        services.AddHostedService(sp => sp.GetRequiredService<ImageJournal>());
        services.AddSingleton<ImageCatalog>();
        services.AddSingleton<ImagePrewarmService>();
        services.AddHostedService(sp => sp.GetRequiredService<ImagePrewarmService>());
        services.AddSingleton<PersonAvatarCleanupService>();
        services.AddSingleton<NoPersonAvatarImageFilter>();
        services.PostConfigure<MvcOptions>(options => options.Filters.AddService<NoPersonAvatarImageFilter>());
        services.AddHostedService<PersonImageUrlCleanerHostedService>();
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
