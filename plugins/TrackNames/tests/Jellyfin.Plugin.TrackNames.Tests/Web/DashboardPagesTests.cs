using System.IO;
using System.Linq;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Web;

/// <summary>
/// The Dashboard pages the plugin lists. It makes a <see cref="Plugin"/>, which sets <c>Plugin.Instance</c>, so it runs
/// with the other tests that do (<see cref="PluginInstanceCollection"/>); the rest of the web tests run alongside.
/// </summary>
[Collection(PluginInstanceCollection.Name)]
public sealed class DashboardPagesTests
{
    [Fact]
    public void TheDashboardPages_FollowTheDashboardRules()
    {
        var scratch = Directory.CreateTempSubdirectory("tracknames-pages-");
        try
        {
            var plugin = (Plugin)PluginIdentityChecks.CreatePlugin(typeof(Plugin), scratch.FullName);

            Assert.Empty(DashboardPageChecks.Check(typeof(Plugin).Assembly, plugin.GetPages()));
            Assert.Equal([Plugin.PageName, Plugin.ScriptPageName], plugin.GetPages().Select(p => p.Name));
            Assert.Equal([true, false], plugin.GetPages().Select(p => p.EnableInMainMenu));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
