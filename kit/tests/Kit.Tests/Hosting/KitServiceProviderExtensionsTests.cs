using System;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.Kit.Tests.TestHosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Hosting;

/// <summary>
/// What a registration's factory asks the provider for (<see cref="KitServiceProviderExtensions"/>): a kit component's
/// logger under <c>Jellyfin.Plugin.&lt;Name&gt;.Kit.&lt;Component&gt;</c>, a plugin class's logger under the class's own
/// name (the category an injected <c>ILogger&lt;T&gt;</c> has), and the plugin's clock.
/// </summary>
public sealed class KitServiceProviderExtensionsTests
{
    [Fact]
    public void KitLogger_IsTheKitComponentsCategory_OfThisPlugin()
    {
        var loggers = Factory();
        using var provider = Provider(loggers.Object, TestKit.Options);

        provider.KitLogger(KitLogComponents.Storage);
        provider.KitLogger(KitMaintenance.LoggerComponent);

        loggers.Verify(f => f.CreateLogger("Jellyfin.Plugin.KitTest.Kit.Storage"), Times.Once);
        loggers.Verify(f => f.CreateLogger("Jellyfin.Plugin.KitTest.Kit.Maintenance"), Times.Once);
    }

    [Fact]
    public void PluginLogger_IsTheClassesOwnTypeName_AsAnInjectedLoggerOfItIs_AndNeverUnderKit()
    {
        var loggers = Factory();
        using var provider = Provider(loggers.Object, TestKit.Options);

        ILogger logger = provider.PluginLogger<FxPluginClass>();
        logger.LogInformation("Reaches the factory's logger");

        var category = typeof(FxPluginClass).FullName!.Replace('+', '.');
        loggers.Verify(f => f.CreateLogger(category), Times.Once);
        loggers.Verify(f => f.CreateLogger(It.Is<string>(c => c.Contains(".Kit.", StringComparison.Ordinal) && !c.StartsWith("Jellyfin.Plugin.Kit.Tests.", StringComparison.Ordinal))), Times.Never);

        // The same category dependency injection gives the class.
        using var injected = new ServiceCollection().AddLogging().AddSingleton(loggers.Object).BuildServiceProvider();
        injected.GetRequiredService<ILogger<FxPluginClass>>().LogInformation("Reaches it too");
        loggers.Verify(f => f.CreateLogger(category), Times.Exactly(2));
    }

    [Fact]
    public void KitClock_IsTheOptionsClock()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var options = new KitOptions
        {
            PluginName = "Kit Test",
            RoutePrefix = "Fx",
            Prefix = "jfkt",
            SchemaPrefix = "Fx",
            DataFolder = "kittest",
            PluginAssembly = typeof(KitServiceProviderExtensionsTests).Assembly,
            Clock = _ => clock
        };
        using var withClock = Provider(Factory().Object, options);
        using var plain = Provider(Factory().Object, TestKit.Options);

        Assert.Same(clock, withClock.KitClock());
        Assert.Same(TimeProvider.System, plain.KitClock());
    }

    private static Mock<ILoggerFactory> Factory()
    {
        var loggers = new Mock<ILoggerFactory>();
        loggers.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(NullLogger.Instance);
        return loggers;
    }

    private static ServiceProvider Provider(ILoggerFactory loggers, KitOptions options)
        => new ServiceCollection().AddSingleton(loggers).AddSingleton(options).BuildServiceProvider();

    private sealed class FxPluginClass;
}
