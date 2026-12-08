using System;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>
/// The decorator in place of Jellyfin's stream repository (spike TR-S1): it wraps a singleton given by its type or an
/// instance; anything else is left alone, with a reason for the log, and the fallback does the work.
/// </summary>
public sealed class StreamRepositoryDecorationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    [Fact]
    public void ATypeRegistration_IsWrapped_AndTheTypeIsResolvedOnce()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMediaStreamRepository, OverrideFixture.RowRepository>();

        var status = StreamRepositoryDecoration.Register(services, turnedOff: false);
        using var provider = services.BuildServiceProvider();

        Assert.True(status.Registered);
        Assert.False(status.IsActive);
        Assert.Single(services, d => d.ServiceType == typeof(IMediaStreamRepository));
        var decorator = Assert.IsType<MediaStreamRepositoryDecorator>(provider.GetRequiredService<IMediaStreamRepository>());
        Assert.Same(provider.GetRequiredService<OverrideFixture.RowRepository>(), decorator.Inner);
        Assert.Same(decorator.Inner, provider.GetRequiredService<StreamRows>().Repository);
        Assert.Same(status, provider.GetRequiredService<DecoratorStatus>());
        Assert.True(status.InUse);
        Assert.True(status.IsActive);
    }

    [Fact]
    public void AnotherPlugin_RegisteringItsOwnRepositoryAfterOurs_LeavesTheDecoratorUnused_AndSaysSo()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMediaStreamRepository, OverrideFixture.RowRepository>();
        var status = StreamRepositoryDecoration.Register(services, turnedOff: false);
        var other = new OverrideFixture.RowRepository();
        services.AddSingleton<IMediaStreamRepository>(other);
        using var provider = services.BuildServiceProvider();

        Assert.Same(other, provider.GetRequiredService<IMediaStreamRepository>());
        Assert.True(status.Registered);
        Assert.False(status.IsActive);
        Assert.Contains("Another plugin", status.Reason, StringComparison.Ordinal);
        Assert.Equal(false, status.Describe()["Active"]);
    }

    [Fact]
    public void AnInstance_IsWrapped()
    {
        var services = new ServiceCollection();
        var rows = new OverrideFixture.RowRepository();
        services.AddSingleton<IMediaStreamRepository>(rows);

        var status = StreamRepositoryDecoration.Register(services, turnedOff: false);
        using var provider = services.BuildServiceProvider();

        Assert.True(status.Registered);
        Assert.Same(rows, Assert.IsType<MediaStreamRepositoryDecorator>(provider.GetRequiredService<IMediaStreamRepository>()).Inner);
        Assert.True(status.IsActive);
        Assert.Same(rows, provider.GetRequiredService<StreamRows>().Repository);
    }

    [Fact]
    public void AFactory_IsLeftAlone_WithAReason()
    {
        var rows = new OverrideFixture.RowRepository();
        var services = new ServiceCollection();
        services.AddSingleton<IMediaStreamRepository>(_ => rows);

        var status = StreamRepositoryDecoration.Register(services, turnedOff: false);
        using var provider = services.BuildServiceProvider();

        Assert.False(status.IsActive);
        Assert.Contains("factory", status.Reason, StringComparison.Ordinal);
        Assert.Same(rows, provider.GetRequiredService<IMediaStreamRepository>());
        Assert.Same(rows, provider.GetRequiredService<StreamRows>().Repository);
    }

    [Fact]
    public void AScopedOrKeyedRegistration_IsLeftAlone()
    {
        var scoped = new ServiceCollection();
        scoped.AddScoped<IMediaStreamRepository, OverrideFixture.RowRepository>();
        var keyed = new ServiceCollection();
        keyed.AddKeyedSingleton<IMediaStreamRepository, OverrideFixture.RowRepository>("other");

        Assert.Contains("Scoped", StreamRepositoryDecoration.Register(scoped, turnedOff: false).Reason, StringComparison.Ordinal);
        Assert.Contains("keyed", StreamRepositoryDecoration.Register(keyed, turnedOff: false).Reason, StringComparison.Ordinal);
        Assert.Equal(typeof(OverrideFixture.RowRepository), scoped.Single(d => d.ServiceType == typeof(IMediaStreamRepository)).ImplementationType);
    }

    [Fact]
    public void NoRegistration_OrTheSwitch_IsNoDecorator()
    {
        var none = new ServiceCollection();
        var off = new ServiceCollection();
        off.AddSingleton<IMediaStreamRepository, OverrideFixture.RowRepository>();

        Assert.Contains("no stream repository", StreamRepositoryDecoration.Register(none, turnedOff: false).Reason, StringComparison.Ordinal);
        var status = StreamRepositoryDecoration.Register(off, turnedOff: true);
        Assert.Contains(StreamRepositoryDecoration.DebugSwitch, status.Reason, StringComparison.Ordinal);
        using var provider = off.BuildServiceProvider();
        Assert.IsType<OverrideFixture.RowRepository>(provider.GetRequiredService<IMediaStreamRepository>());
    }

    [Fact]
    public void TheSwitch_IsOffInARelease()
    {
#if !DEBUG
        Environment.SetEnvironmentVariable(StreamRepositoryDecoration.DebugSwitch, "1");
        try
        {
            Assert.False(StreamRepositoryDecoration.TurnedOffForTesting());
        }
        finally
        {
            Environment.SetEnvironmentVariable(StreamRepositoryDecoration.DebugSwitch, null);
        }
#else
        Assert.False(StreamRepositoryDecoration.TurnedOffForTesting());
#endif
    }

    [Fact]
    public void TheRegistrator_WrapsJellyfinsRepository_AndResolvingIt_NeverResolvesTheLibrary()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        var services = new ServiceCollection();
        services.AddSingleton(host.Object).AddLogging();
        ServerFakes.Add(services, _temp.Path);
        services.AddSingleton<IMediaStreamRepository, OverrideFixture.RowRepository>();
        var libraryResolved = 0;
        services.AddSingleton(_ =>
        {
            libraryResolved++;
            return Mock.Of<ILibraryManager>();
        });

        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<IMediaStreamRepository>();
        repository.SaveMediaStreams(Guid.NewGuid(), [Streams.Audio(1, "x", "ac3", 2, "eng", 192_000)], CancellationToken.None);

        Assert.IsType<MediaStreamRepositoryDecorator>(repository);
        Assert.True(provider.GetRequiredService<DecoratorStatus>().IsActive);
        Assert.Equal(1, provider.GetRequiredService<OverrideFixture.RowRepository>().Saves);
        Assert.Equal(0, libraryResolved);
    }

    public void Dispose() => _temp.Dispose();
}
