using System;
using System.Collections.Generic;
using Jellyfin.Plugin.LibraryMaintenance.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.LibraryMaintenance.Tests;

/// <summary>
/// The provider's relay of a save to the services that listen for it.
/// </summary>
public sealed class PluginConfigurationProviderTests
{
    [Fact]
    public void AListenerThatThrows_DoesNotKeepTheNextOneFromHearingOfTheSave()
    {
        var logger = new RecordingLogger<PluginConfigurationProvider>();
        using var provider = new PluginConfigurationProvider(logger);
        var heard = new List<string>();
        provider.Changed += (_, _) =>
        {
            heard.Add("first");
            throw new InvalidOperationException("A listener failed.");
        };
        provider.Changed += (_, _) => heard.Add("second");

        provider.OnSaved(null, new PluginConfigurationChangedEventArgs(new PluginConfiguration(), new PluginConfiguration { DuplicatesEnabled = false }));

        Assert.Equal(["first", "second"], heard);
        var warning = Assert.Single(logger.Lines, l => l.Level == LogLevel.Warning);
        Assert.IsType<InvalidOperationException>(warning.Exception);
    }
}
