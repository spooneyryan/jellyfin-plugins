using Jellyfin.Plugin.LibraryMaintenance.Configuration;
using Xunit;

namespace Jellyfin.Plugin.LibraryMaintenance.Tests;

/// <summary>
/// The start-up line's three states: on, off in the settings, or not available on a server that isn't Windows.
/// </summary>
public sealed class LibraryMaintenanceStartupTests
{
    [Theory]
    [InlineData(true, true, true, true, "on", "on", "on")]
    [InlineData(false, false, false, true, "off in the settings", "off in the settings", "off in the settings")]
    [InlineData(true, true, true, false, "on", "not available: the server isn't Windows", "not added: the server isn't Windows")]
    public void TheLine_SaysWhichHalvesAreOn_AndWhyNot(bool duplicates, bool move, bool webUi, bool windows, string expectedDuplicates, string expectedMove, string expectedWebUi)
    {
        var configuration = new PluginConfiguration { DuplicatesEnabled = duplicates, MoveEnabled = move, EnableWebUi = webUi };

        Assert.Equal((expectedDuplicates, expectedMove, expectedWebUi), LibraryMaintenanceStartup.States(configuration, windows));
    }
}
