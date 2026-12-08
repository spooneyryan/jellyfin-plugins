using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Api;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Jellyfin.Plugin.Kit.Web;
using Jellyfin.Plugin.TrackNames.Api;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Settings;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Web;

/// <summary>
/// Track Names' ClientScript: the item menu's <b>Rename audio tracks…</b> entry and its dialog, built by the kit's
/// EmbeddedScript from <c>Web/js</c> and <c>Web/css</c>; node's syntax check, the kit's generic ClientScript checks and the
/// dialog's own tests in the kit's fake page (<c>rename.test.mjs</c>); the anonymous ClientScript route; the index.html
/// tag while <c>EnableWebUi</c> is on; the ClientHealth reports; a sentence for every eligibility code.
/// </summary>
public sealed class ClientScriptTests
{
    private static readonly Lazy<EmbeddedScript> Scripts = new(() => new EmbeddedScript(TrackNamesKit.Options, NullLoggerFactory.Instance));

    private static readonly string WebTestsFolder = Path.Combine(
        PluginIdentityChecks.FindRepositoryRoot(), "plugins", "TrackNames", "tests", "Jellyfin.Plugin.TrackNames.Tests", "Web");

    private static readonly string BuildVersion = BuildYaml.Load(Path.Combine(PluginIdentityChecks.FindRepositoryRoot(), "plugins", "TrackNames", JellyfinLine.BuildYamlName)).Version;

    private static readonly string Mvid8 = typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];

    private const string Report = """
        { "WebVersion": "10.11.5", "Client": "Jellyfin Web", "ClientVersion": "10.11.5", "Layout": "Desktop", "Experimental": false,
          "PluginVersion": "0.12.8.0", "Missing": [ { "Anchor": "renameIcon", "View": "menus", "Count": 1 } ] }
        """;

    private readonly PluginConfiguration _configuration = new();

    [Fact]
    public void TheWebFiles_AreEmbeddedByTheKit_InNameOrder()
    {
        var assembly = typeof(Plugin).Assembly;

        Assert.Equal(
            ["Web.js.10-selectors.js", "Web.js.20-api.js", "Web.js.30-texts.js", "Web.js.40-menu.js", "Web.js.50-dialog.js", "Web.js.55-dialog-save.js", "Web.js.90-main.js"],
            EmbeddedScript.ResourceNames(assembly, EmbeddedScript.ScriptFolder, ".js"));
        Assert.Equal(["Web.css.tracknames.css"], EmbeddedScript.ResourceNames(assembly, EmbeddedScript.CssFolder, ".css"));
    }

    [Fact]
    public void TheClientScript_CarriesTheBuild_AndItsStyles()
    {
        var script = Scripts.Value.ClientScriptText;

        Assert.Contains("var KIT_BUILD = {\"plugin\":\"Track Names\",\"prefix\":\"jftn\",\"route\":\"TrackNames\",\"version\":\"" + BuildVersion + "\"", script, StringComparison.Ordinal);
        Assert.Contains("// ---- Web/js/10-selectors.js\n", script, StringComparison.Ordinal);
        Assert.Contains("// ---- Web/js/90-main.js\n", script, StringComparison.Ordinal);
        Assert.Contains(".jftn-rename-panel .jftn-native-dialog-body{", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__PFX__", script, StringComparison.Ordinal);

        // The anchors of anchors.json are in the script, for kit.anchors and the health reports.
        Assert.Contains("{\"name\":\"renameIcon\",", script, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAnchorList_IsValid_AndEveryAnchorIsReportable()
    {
        var assembly = typeof(Plugin).Assembly;
        var catalog = WebAnchorCatalog.Load(assembly, assembly);

        Assert.Empty(catalog.Problems);
        Assert.Equal(["renameIcon"], catalog.Anchors.Where(a => !a.Name.StartsWith(WebAnchorCatalog.KitNamePrefix, StringComparison.Ordinal)).Select(a => a.Name));
        Assert.True(catalog.Accepts("renameIcon", "menus"));
        Assert.True(catalog.Accepts("kit.detailsMoreButton", "menus"));
        Assert.All(catalog.Anchors.Where(a => !a.Name.StartsWith(WebAnchorCatalog.KitNamePrefix, StringComparison.Ordinal)), a => Assert.False(a.Required));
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
        var run = await KitScriptChecks.RunClientScriptTestsAsync(Scripts.Value.ClientScriptText, TrackNamesKit.Options.Prefix, TestContext.Current.CancellationToken);
        Assert.SkipWhen(run is null, "Node.js is not on the PATH.");

        Assert.True(run!.ExitCode == 0, run.Output);
        Assert.Contains("# pass 3", run.StandardOutput, StringComparison.Ordinal);
    }

    /// <summary>
    /// rename.test.mjs: the item-menu entry (who and what it is for, the eligibility batches, the details page) and the
    /// dialog (the rows, Commentary, the kind, Reset, set-aside names, where to save, the preview, the save, the errors,
    /// the keys).
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task TheRenameUi_PassesItsTests_InAFakePage()
    {
        var testFile = Path.Combine(WebTestsFolder, "rename.test.mjs");
        var run = await KitScriptChecks.RunTestFileAsync(testFile, Scripts.Value.ClientScriptText, TrackNamesKit.Options.Prefix, TestContext.Current.CancellationToken);
        Assert.SkipWhen(run is null, "Node.js is not on the PATH.");

        Assert.True(run!.ExitCode == 0, run.Output);
        Assert.Contains("# fail 0", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("# skipped 0", run.StandardOutput, StringComparison.Ordinal);

        // Every test of the file ran.
        var declared = Regex.Matches(await File.ReadAllTextAsync(testFile, TestContext.Current.CancellationToken), @"(?m)^test\(").Count;
        Assert.Contains("# pass " + declared.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n", run.StandardOutput.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryFileRefusal_AndEveryStaleReason_IsAServerCode_TheDialogKnows()
    {
        // The dialog shows the server's own sentence for a refusal; it singles out the ones that rule the container
        // out, and words the reasons a kept name was set aside. Those codes must be the server's.
        var dialog = Resource("Web.js.50-dialog.js");
        var texts = Resource("Web.js.30-texts.js");
        var kindCodes = Regex.Match(dialog, @"TR_FILE_KIND_CODES = \[([^\]]*)\]").Groups[1].Value;
        var refusals = typeof(TrackNames.Files.FileRefusals).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToHashSet(StringComparer.Ordinal);
        Assert.All(Regex.Matches(kindCodes, "'([A-Za-z]+)'").Select(m => m.Groups[1].Value), code => Assert.Contains(code, refusals));

        var stale = Regex.Match(texts, @"TR_STALE_TEXTS = Object\.freeze\(\{(.*?)\n\}\);", RegexOptions.Singleline).Groups[1].Value;
        var reasons = typeof(StaleReasons).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).Order(StringComparer.Ordinal);
        Assert.Equal(reasons, Regex.Matches(stale, @"^\s*([A-Za-z]+):", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/jf")]
    public async Task ClientScript_IsAnonymousJavaScript_WithTheMvidAsETag(string baseUrl)
    {
        await using var host = await StartAsync(baseUrl);
        var scripts = host.Services.GetRequiredService<EmbeddedScript>();

        using var response = await host.SendAsync(HttpMethod.Get, "/TrackNames/ClientScript?v=" + BuildVersion + "-" + Mvid8);
        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using var current = await host.SendAsync(HttpMethod.Get, "/TrackNames/ClientScript", r => r.Headers.TryAddWithoutValidation("If-None-Match", response.Headers.ETag!.Tag));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Equal("\"" + typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N") + "\"", response.Headers.ETag?.Tag);
        Assert.Equal(scripts.ClientScriptText, new UTF8Encoding(false, true).GetString(body));
        Assert.Equal(HttpStatusCode.NotModified, current.StatusCode);
    }

    [Theory]
    [InlineData("", "/web/index.html")]
    [InlineData("/jf", "/web/")]
    public async Task IndexHtml_GetsTheTagOnce_WhileEnableWebUiIsOn(string baseUrl, string path)
    {
        await using var host = await StartAsync(baseUrl);
        var tag = "<script data-jftn-plugin=\"" + BuildVersion + "\" src=\"../TrackNames/ClientScript?v=" + BuildVersion + "-" + Mvid8 + "\" defer></script>";

        var on = await host.GetStringAsync(path);
        _configuration.EnableWebUi = false;
        var off = await host.GetStringAsync(path);

        Assert.Contains(tag + "</body>", on, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(on, "data-jftn-plugin"));
        Assert.Equal(WebHostHarness.SyntheticIndexHtml, off);
    }

    [Fact]
    public void TheTagLoadsTheClientScriptRoute_UnderAnyBaseUrl()
    {
        var route = typeof(TrackNamesController).GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>().Single().Template;
        var action = typeof(TrackNamesController).GetMethod(nameof(TrackNamesController.GetTrackNamesClientScript))!
            .GetCustomAttributes(typeof(HttpGetAttribute), false).Cast<HttpGetAttribute>().Single().Template;

        foreach (var baseUrl in new[] { string.Empty, "/jf" })
        {
            var resolved = new Uri(new Uri("http://127.0.0.1:8097" + baseUrl + "/web/index.html"), "../TrackNames/ClientScript?v=1");
            Assert.Equal(baseUrl + "/" + route + "/" + action, resolved.AbsolutePath);
        }
    }

    [Fact]
    public async Task AMissingAnchorReport_Answers204_AndIsListedInDiagnostics_WhileReportingIsOn()
    {
        await using var host = await StartAsync(string.Empty);

        using var anonymous = await Post(host, null);
        using var report = await Post(host, "user");
        var listed = await ClientHealth(host);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, report.StatusCode);
        var entry = Assert.Single(listed.EnumerateArray());
        Assert.Equal("renameIcon", entry.GetProperty("Anchor").GetString());
        Assert.Equal("menus", entry.GetProperty("View").GetString());
        Assert.False(entry.GetProperty("Required").GetBoolean());
    }

    [Fact]
    public async Task WithReportingOff_AReportIsDropped()
    {
        await using var host = await StartAsync(string.Empty);
        _configuration.ReportWebAnchorProblems = false;

        using var report = await Post(host, "user");

        Assert.Equal(HttpStatusCode.NoContent, report.StatusCode);
        Assert.Empty((await ClientHealth(host)).EnumerateArray());
    }

    private static Task<HttpResponseMessage> Post(WebHostHarness host, string? caller)
        => host.SendAsync(HttpMethod.Post, "/TrackNames/Diagnostics/ClientHealth", request =>
        {
            request.Content = new StringContent(Report, Encoding.UTF8, "application/json");
            if (caller is not null)
            {
                request.Headers.Add(JellyfinAuth.CallerHeader, caller);
                request.Headers.Add(JellyfinAuth.UserIdHeader, "f1e2d3c4000000000000000000000001");
            }
        });

    private static async Task<JsonElement> ClientHealth(WebHostHarness host)
    {
        using var response = await host.SendAsync(HttpMethod.Get, "/TrackNames/Admin/Diagnostics", r => r.Headers.Add(JellyfinAuth.CallerHeader, "admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.GetProperty("ClientHealth").Clone();
    }

    private static string Resource(string name)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " isn't embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private Task<WebHostHarness> StartAsync(string baseUrl)
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        var registered = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(registered, host.Object);
        var provider = new Mock<IPluginConfigurationProvider>();
        provider.Setup(p => p.GetConfiguration()).Returns(() => _configuration);

        return new WebHostHarness()
            .WithBaseUrl(baseUrl)
            .WithServices(services =>
            {
                // The registrator's own descriptors for the kit, the script, the index.html middleware and the diagnostics.
                foreach (var descriptor in registered.Where(d => d.ServiceType == typeof(KitOptions) || d.ServiceType == typeof(KitAbiStatus)
                    || d.ServiceType == typeof(EmbeddedScript) || d.ServiceType == typeof(IEmbeddedScript) || d.ServiceType == typeof(IStartupFilter)
                    || (d.ServiceType.Namespace == "Jellyfin.Plugin.Kit.Diagnostics" && d.ServiceType.Name != "IKitDiagnosticsSource")))
                {
                    services.Add(descriptor);
                }

                services.AddSingleton(Mock.Of<ITrackNamesSettings>());
                services.AddSingleton(provider.Object);
            })
            .WithMvc(typeof(TrackNamesController), typeof(TrackNamesAdminController), typeof(TrackNamesDiagnosticsController))
            .StartAsync();
    }
}
