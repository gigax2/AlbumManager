using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TvHomeRows.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TvHomeRows
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public static Plugin? Instance { get; private set; }

        public override string Name => "TV Home Rows";

        public override string Description => "Missed episodes first in Next Up, whole shows in Recently Added.";

        public override Guid Id => new Guid("0cb7f2f4-6a53-4b0b-8a43-6d1f0b7c25e9");

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo { Name = "TvHomeRows", EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html" }
        };
    }

    // Both rows are made by a service of Jellyfin's. Each is replaced by one that asks the original and changes its answer.
    public class ServiceRegistrator : IPluginServiceRegistrator
    {
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            Wrap<ITVSeriesManager, NextUpRow>(serviceCollection);
            Wrap<IUserViewManager, RecentlyAddedRow>(serviceCollection);
        }

        private static void Wrap<TService, TWrapper>(IServiceCollection services)
            where TService : class
            where TWrapper : TService
        {
            var original = services.Last(s => s.ServiceType == typeof(TService));
            services.Remove(original);
            services.Add(new ServiceDescriptor(
                typeof(TService),
                provider => ActivatorUtilities.CreateInstance<TWrapper>(provider, (TService)Create(provider, original)),
                original.Lifetime));
        }

        private static object Create(IServiceProvider provider, ServiceDescriptor service) =>
            service.ImplementationInstance
            ?? service.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, service.ImplementationType!);
    }
}
