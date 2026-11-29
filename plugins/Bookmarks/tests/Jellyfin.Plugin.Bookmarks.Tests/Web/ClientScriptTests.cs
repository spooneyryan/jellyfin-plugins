using Jellyfin.Plugin.Kit.TestSupport;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bookmarks.Services;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Jellyfin.Plugin.Kit.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Bookmarks.Tests.Web;

/// <summary>
/// Bookmarks' web client on the kit: the Web/js files built into one ClientScript by the kit's
/// EmbeddedScript, checked with node (syntax, the kit's generic ClientScript checks and Bookmarks' own UI tests in
/// bookmarks.test.mjs), the coupling policy, and the anonymous ClientScript action over HTTP.
/// </summary>
public sealed class ClientScriptTests
{
    private static readonly string BookmarksScriptTests = Path.Combine(
        PluginIdentityChecks.FindRepositoryRoot(), "plugins", "Bookmarks", "tests", "Jellyfin.Plugin.Bookmarks.Tests", "Web", "bookmarks.test.mjs");

    private static readonly Lazy<EmbeddedScript> Scripts = new(() => new EmbeddedScript(BookmarksKit.Options, NullLoggerFactory.Instance));

    [Fact]
    public void TheWebFiles_AreEmbeddedByTheKit_InTheWebFolderLayout()
    {
        var assembly = typeof(Plugin).Assembly;

        Assert.Equal(
            new[]
            {
                "Web.js.10-selectors.js", "Web.js.20-api.js", "Web.js.30-editor.js", "Web.js.35-lists.js", "Web.js.36-name-dialog.js", "Web.js.40-player.js", "Web.js.41-timeline.js", "Web.js.42-frames.js", "Web.js.50-detail.js", "Web.js.52-detail-rows.js", "Web.js.60-page-bookmarks.js",
#if KIT_DEMOS
                "Web.js.60-pagedemo.js",
#endif
                "Web.js.70-page-clips.js", "Web.js.72-playlist-export.js", "Web.js.75-page-clips-admin.js", "Web.js.90-main.js"
            },
            EmbeddedScript.ResourceNames(assembly, EmbeddedScript.ScriptFolder, ".js"));
        Assert.Equal(["Web.css.bookmarks.css"], EmbeddedScript.ResourceNames(assembly, EmbeddedScript.CssFolder, ".css"));

        // Bookmarks 1.0's single bookmarks.js resource is gone; the only other scripts are the kit's.
        Assert.Equal(
            ["Kit.kit.js"],
            assembly.GetManifestResourceNames().Where(n => n.EndsWith(".js", StringComparison.Ordinal) && !n.StartsWith(EmbeddedScript.ScriptFolder, StringComparison.Ordinal)));
    }

    [Fact]
    public void TheClientScript_CarriesBookmarksBuild_AndItsStyles()
    {
        var script = Scripts.Value.ClientScriptText;

        Assert.Contains("var KIT_BUILD = {\"plugin\":\"Bookmarks And Clips\",\"prefix\":\"jfbm\",\"route\":\"Bookmarks\",\"version\":\"" + JellyfinLine.VersionOf(typeof(Plugin)) + "\",\"kit\":\"" + KitBuild.KitVersion + "\"", script, StringComparison.Ordinal);
        Assert.Contains("// ---- Web/js/90-main.js\n", script, StringComparison.Ordinal);
        Assert.Contains(".jfbm-row{", script, StringComparison.Ordinal);
        Assert.Contains(".jfbm-toast{", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__PFX__", script, StringComparison.Ordinal);
        Assert.Null(Scripts.Value.AdminScriptText);
    }

    [Fact]
    public void TheWebFiles_FollowTheCouplingPolicy()
    {
        Assert.Empty(WebCouplingChecks.CheckPluginScripts(typeof(Plugin).Assembly));
        Assert.Empty(WebCouplingChecks.CheckPluginStyles(typeof(Plugin).Assembly));
    }

    [Fact]
    public void TheWebFilesAndTheSettingsPage_NeverCallReplaceChildren()
    {
        // Chrome before 86, the browser of many smart TVs, has no replaceChildren: the scripts empty a node with kit.clear,
        // and the settings page (where the kit may not be loaded) with its own setChildren, which work there too.
        var assembly = typeof(Plugin).Assembly;
        var sources = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(EmbeddedScript.ScriptFolder, StringComparison.Ordinal) && n.EndsWith(".js", StringComparison.Ordinal))
            .Select(n => (Name: n, Text: ReadResource(assembly, n)))
            .ToList();
        var page = ReadResource(assembly, "Jellyfin.Plugin.Bookmarks.Configuration.configPage.html");
        var inline = Regex.Match(page, "<script type=\"text/javascript\">(?<code>.*?)</script>", RegexOptions.Singleline, TimeSpan.FromSeconds(5));
        Assert.True(inline.Success, "the settings page has its inline script");
        sources.Add(("configPage.html", inline.Groups["code"].Value));

        Assert.True(sources.Count > 10);
        Assert.Empty(sources.Where(s => JsSource.Parse(s.Text).Code.Contains("replaceChildren", StringComparison.Ordinal)).Select(s => s.Name));
        Assert.Contains("setChildren(", JsSource.Parse(inline.Groups["code"].Value).Code, StringComparison.Ordinal);
    }

    private static string ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("no resource " + name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task TheClientScript_PassesNodeCheck()
    {
        var run = await KitScriptChecks.CheckSyntaxAsync(Scripts.Value.ClientScriptText, module: false, TestContext.Current.CancellationToken);
        Assert.SkipWhen(run is null, "Node.js is not on the PATH.");

        Assert.True(run!.ExitCode == 0, run.Output);
    }

    [Fact]
    public async Task TheClientScript_PassesTheKitsClientScriptChecks()
    {
        var run = await KitScriptChecks.RunClientScriptTestsAsync(Scripts.Value.ClientScriptText, BookmarksKit.Options.Prefix, TestContext.Current.CancellationToken);
        Assert.SkipWhen(run is null, "Node.js is not on the PATH.");

        Assert.True(run!.ExitCode == 0, run.Output);
        Assert.Contains("# pass 3", run.StandardOutput, StringComparison.Ordinal);
    }

    /// <summary>
    /// bookmarks.test.mjs: Bookmarks 1.0's web UI, with 1.1's editor, badges and delete confirmation (through 1.6.0's
    /// Bookmarks row of cards, which took the "My bookmarks" section's place), and 1.1's player: the name dialog, "Always
    /// ask", the chapter suggestion, the pause, scopedKeys on every dialog and ShowPlayerButtons.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task TheBookmarksUi_PassesItsTests_InAFakePage()
    {
        var run = await KitScriptChecks.RunTestFileAsync(BookmarksScriptTests, Scripts.Value.ClientScriptText, BookmarksKit.Options.Prefix, TestContext.Current.CancellationToken);
        Assert.SkipWhen(run is null, "Node.js is not on the PATH.");

        Assert.True(run!.ExitCode == 0, run.Output);
        Assert.Contains("# fail 0", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("# pass 0", run.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/jf")]
    public async Task ClientScript_IsAnonymousJavaScript_WithTheMvidAsETag(string baseUrl)
    {
        await using var host = await StartAsync(baseUrl);
        var scripts = host.Services.GetRequiredService<EmbeddedScript>();

        using var response = await host.SendAsync(HttpMethod.Get, "/Bookmarks/ClientScript?v=1.0.0.0-00000000");
        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using var current = await host.SendAsync(HttpMethod.Get, "/Bookmarks/ClientScript", r => r.Headers.TryAddWithoutValidation("If-None-Match", response.Headers.ETag!.Tag));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Equal("\"" + typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N") + "\"", response.Headers.ETag?.Tag);
        Assert.Equal(scripts.ClientScriptText, new UTF8Encoding(false, true).GetString(body));
        Assert.Equal(HttpStatusCode.NotModified, current.StatusCode);
    }

    private static Task<WebHostHarness> StartAsync(string baseUrl)
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        var registered = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(registered, host.Object);

        return new WebHostHarness()
            .WithBaseUrl(baseUrl)
            .WithServices(services =>
            {
                // The registrator's own descriptors for the kit and the script; the controller's other dependencies as mocks.
                foreach (var descriptor in registered.Where(d => d.ServiceType == typeof(KitOptions) || d.ServiceType == typeof(KitAbiStatus)
                    || d.ServiceType == typeof(EmbeddedScript) || d.ServiceType == typeof(IEmbeddedScript)))
                {
                    services.Add(descriptor);
                }

                services.AddSingleton(Mock.Of<IBookmarkManager>());
                services.AddSingleton(Mock.Of<IBookmarkQuery>());
                services.AddSingleton(Mock.Of<IBookmarkPreferences>());
                services.AddSingleton(Mock.Of<IUserManager>());
            })
            .WithMvc(typeof(Bookmarks.Api.BookmarksController))
            .StartAsync();
    }
}
