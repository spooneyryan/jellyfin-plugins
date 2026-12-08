using System;
using System.Linq;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.Web;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Settings;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests;

/// <summary>
/// The kit's ABI guard in Track Names' registrator, and what it registers: the kit, the Dashboard page's script, the
/// diagnostics with the settings' entry, and the settings.
/// </summary>
public sealed class PluginServiceRegistratorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnItsLine_RegistersTheKitAndTheServices(bool laterPatch)
    {
        var services = Register(laterPatch ? JellyfinLine.LaterPatchVersion : JellyfinLine.ServerVersion);

        var status = Assert.IsType<KitAbiStatus>(Assert.Single(services, d => d.ServiceType == typeof(KitAbiStatus)).ImplementationInstance);
        Assert.True(status.IsActive);
        Assert.Same(TrackNamesKit.Options, Assert.Single(services, d => d.ServiceType == typeof(KitOptions)).ImplementationInstance);
        Assert.Single(services, d => d.ServiceType == typeof(IEmbeddedScript));
        Assert.Single(services, d => d.ServiceType == typeof(IKitDiagnostics));
        Assert.Equal(typeof(PluginConfigurationProvider), Assert.Single(services, d => d.ServiceType == typeof(IPluginConfigurationProvider)).ImplementationType);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(SettingsService)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(ITrackNamesSettings)).Lifetime);
        Assert.Equal(Guid.Parse(Plugin.PluginId), TrackNamesKit.Options.PluginId);
    }

    [Fact]
    public void OnItsLine_TheSettingsAreOneService_WithADiagnosticsEntryThatNeverHoldsTheKey()
    {
        var configuration = new PluginConfiguration { AnthropicApiKey = "sk-ant-test-0000" };
        var registered = Register(JellyfinLine.ServerVersion);
        IServiceCollection services = new ServiceCollection();
        foreach (var descriptor in registered.Where(d => d.ServiceType != typeof(IPluginConfigurationProvider)))
        {
            services.Add(descriptor);
        }

        var provider = new Mock<IPluginConfigurationProvider>();
        provider.Setup(p => p.GetConfiguration()).Returns(configuration);
        services.AddLogging();
        services.AddSingleton(provider.Object);
        using var built = services.BuildServiceProvider();

        Assert.Same(built.GetRequiredService<SettingsService>(), built.GetRequiredService<ITrackNamesSettings>());
        var source = Assert.Single(built.GetServices<IKitDiagnosticsSource>(), s => s.Key == "Settings");
        var described = Assert.IsType<System.Collections.Generic.IDictionary<string, object?>>(source.Describe(), exactMatch: false);
        Assert.Equal(true, described["AnthropicApiKeySet"]);
        Assert.Equal(PluginConfiguration.DefaultModel, described["Model"]);
        Assert.Equal(true, described["EnableWebUi"]);
        Assert.Equal(true, described["EnableContextMenu"]);
        Assert.DoesNotContain(described.Values, v => v is string s && s.Contains("sk-ant", StringComparison.Ordinal));
    }

    [Fact]
    public void OnItsLine_AddsOnlyTheIndexHtmlInjection_TheScheduleKeeperAndTheNamesWiring_AndNoPageHosting()
    {
        // The only startup filter is the kit's index.html injection, which adds the ClientScript's tag (the rename
        // dialog) while EnableWebUi is on; the Dashboard page is jellyfin-web's own (IHasWebPages). The hosted services
        // keep the scan task's triggers in line with the setting, listen to the library for the kept names, and start the
        // file jobs' worker (which recovers interrupted writes first).
        var services = Register(JellyfinLine.ServerVersion);

        var filter = Assert.Single(services, d => d.ServiceType == typeof(IStartupFilter));
        Assert.Equal("Jellyfin.Plugin.Kit.Web.IndexHtmlInjectionStartupFilter", filter.ImplementationType?.FullName);
        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        Assert.Equal(3, hosted.Count);
        Assert.All(hosted, h => Assert.NotNull(h.ImplementationFactory));
        Assert.DoesNotContain(services, d => d.ServiceType.FullName == "Jellyfin.Plugin.Kit.Web.Pages.IKitPages");
        Assert.Empty(TrackNamesKit.Options.Pages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnAnotherLine_RegistersOnlyTheInactiveStatus(bool older)
    {
        var services = Register(older ? "10.10.7" : JellyfinLine.OtherLineVersion);

        var status = Assert.IsType<KitAbiStatus>(Assert.Single(services).ImplementationInstance);
        Assert.False(status.IsActive);
    }

    private static ServiceCollection Register(string version)
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(Version.Parse(version));
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        return services;
    }
}
