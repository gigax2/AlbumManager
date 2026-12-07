using System;
using System.Collections.Generic;
using Jellyfin.Plugin.HideTagged.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.HideTagged
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public static Plugin? Instance { get; private set; }

        public override string Name => "Hide Tagged";

        public override string Description => "Decides by tags which albums and artists the Albums, Album Artists and Artists pages show.";

        public override Guid Id => new Guid("6f1b0a52-3f0e-4c6e-9a57-2b8f6d1c9e44");

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo { Name = "HideTagged", EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html" }
        };
    }

    public class ServiceRegistrator : IPluginServiceRegistrator
    {
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            serviceCollection.AddSingleton<HiddenItems>();
            serviceCollection.AddSingleton<HideTaggedFilter>();
            serviceCollection.PostConfigure<MvcOptions>(options => options.Filters.AddService<HideTaggedFilter>());
        }
    }
}
