using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Jellyfin.Plugin.Kit.Web;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Web;

/// <summary>
/// Track Names' Dashboard page: the page HTML (no data, no script, no <c>${</c>), the <c>TrackNamesJs</c> stub, and
/// the AdminScript module the kit builds from <c>Web/admin</c> (node's syntax check, the kit's AdminScript checks, the
/// coupling policy, and the page's own tests in the kit's fake page, <c>admin.test.mjs</c>), served anonymously with the
/// MVID as its ETag. The pages' own check, which makes a <see cref="Plugin"/>, is <see cref="DashboardPagesTests"/>.
/// </summary>
public sealed class WebTests
{
    // The fake page's fetch for a module run in Node's realm (TheAdminScript_PassesTheKitsAdminScriptChecks): the kit's check
    // makes the fake page's window and document globals, but not its fetch.
    private const string PageFetch = "const fetch = function (url, init) { return window.fetch(url, init); };\n";

    private static readonly Lazy<EmbeddedScript> Scripts = new(() => new EmbeddedScript(TrackNamesKit.Options, NullLoggerFactory.Instance));

    private static readonly string WebTestsFolder = Path.Combine(
        PluginIdentityChecks.FindRepositoryRoot(), "plugins", "TrackNames", "tests", "Jellyfin.Plugin.TrackNames.Tests", "Web");

    // The version the build says (build.12.yaml), so a development build's bump doesn't touch these tests.
    private static readonly string BuildVersion = BuildYaml.Load(Path.Combine(PluginIdentityChecks.FindRepositoryRoot(), "plugins", "TrackNames", JellyfinLine.BuildYamlName)).Version;

    [Fact]
    public void TheDashboardPage_IsTheAdminScriptsSkeleton_WithNoScriptOfItsOwn()
    {
        var html = Resource("Jellyfin.Plugin.TrackNames.Configuration.configPage.html");

        Assert.Contains("id=\"TrackNamesConfigPage\" data-role=\"page\" class=\"page type-interior pluginConfigurationPage\" data-title=\"Track Names\" data-controller=\"__plugin/TrackNamesJs\"", html, StringComparison.Ordinal);
        Assert.Contains("<p id=\"TrackNamesScriptNote\">Loading the page…</p>", html, StringComparison.Ordinal);
        Assert.Contains("<div id=\"TrackNamesRoot\"></div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("${", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain(" is=\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", html, StringComparison.Ordinal);

        var stub = Stub();
        Assert.Contains("export default function TrackNamesPage(view, params) {", stub, StringComparison.Ordinal);
        Assert.Contains("import(ApiClient.getUrl('TrackNames/AdminScript')).then(function (module) {", stub, StringComparison.Ordinal);
        Assert.Contains("module.mount(view, params || {});", stub, StringComparison.Ordinal);
        Assert.Contains("note.textContent = 'The Track Names page could not load its script.", stub, StringComparison.Ordinal);
        Assert.DoesNotContain("viewshow", stub, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", stub, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAdminScript_IsBuiltFromWebAdmin_InNameOrder_AndExportsMount()
    {
        var assembly = typeof(Plugin).Assembly;
        var script = Scripts.Value.AdminScriptText;

        Assert.NotNull(script);
        Assert.Equal(
            ["Web.admin.js.10-common.js", "Web.admin.js.15-texts.js", "Web.admin.js.20-api.js", "Web.admin.js.30-later.js", "Web.admin.js.40-candidates.js", "Web.admin.js.50-history.js", "Web.admin.js.70-settings.js", "Web.admin.js.90-mount.js"],
            EmbeddedScript.ResourceNames(assembly, EmbeddedScript.AdminScriptFolder, ".js"));
        Assert.Equal(["Web.admin.css.tracknames-admin.css"], EmbeddedScript.ResourceNames(assembly, EmbeddedScript.AdminCssFolder, ".css"));
        Assert.Contains("const KIT_BUILD = {\"plugin\":\"Track Names\",\"prefix\":\"jftn\",\"route\":\"TrackNames\",\"version\":\"" + BuildVersion + "\"", script, StringComparison.Ordinal);
        Assert.Contains("// ---- Web/admin/js/90-mount.js\n", script, StringComparison.Ordinal);
        Assert.EndsWith("export { mount };\n", script, StringComparison.Ordinal);
        Assert.Contains(".jftn-page-tab{", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__PFX__", script, StringComparison.Ordinal);

        // The other scripts: the ClientScript's (ClientScriptTests), the kit's and the stub.
        Assert.Equal(
            ["Jellyfin.Plugin.TrackNames.Configuration.TrackNamesJs.js", "Kit.kit.js"],
            assembly.GetManifestResourceNames().Where(n => n.EndsWith(".js", StringComparison.Ordinal)
                && !n.StartsWith(EmbeddedScript.AdminScriptFolder, StringComparison.Ordinal)
                && !n.StartsWith(EmbeddedScript.ScriptFolder, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheWebFiles_FollowTheCouplingPolicy_AndDeclareTheirAnchors()
    {
        Assert.Empty(WebCouplingChecks.CheckPluginScripts(typeof(Plugin).Assembly));
        Assert.Empty(WebCouplingChecks.CheckPluginStyles(typeof(Plugin).Assembly));
        Assert.Empty(WebCouplingChecks.CheckAnchors(typeof(Plugin).Assembly));
    }

    [Fact]
    public async Task TheDashboardStub_AndTheAdminScript_PassNodeCheck_AsModules()
    {
        var stub = await KitScriptChecks.CheckSyntaxAsync(Stub(), module: true, TestContext.Current.CancellationToken);
        Assert.SkipWhen(stub is null, "Node.js is not on the PATH.");
        Assert.True(stub!.ExitCode == 0, stub.Output);

        var admin = await KitScriptChecks.CheckSyntaxAsync(Scripts.Value.AdminScriptText!, module: true, TestContext.Current.CancellationToken);
        Assert.True(admin!.ExitCode == 0, admin.Output);
    }

    [Fact]
    public async Task TheAdminScript_PassesTheKitsAdminScriptChecks()
    {
        var run = await KitScriptChecks.RunAdminScriptTestsAsync(PageFetch + Scripts.Value.AdminScriptText, TrackNamesKit.Options.Prefix, cancellationToken: TestContext.Current.CancellationToken);
        Assert.SkipWhen(run is null, "Node.js is not on the PATH.");

        Assert.True(run!.ExitCode == 0, run.Output);
        Assert.Contains("# pass 1", run.StandardOutput, StringComparison.Ordinal);
    }

    /// <summary>
    /// admin.test.mjs: the page in the kit's fake page: the tabs, the later tabs' words, the keyboard, the Settings tab
    /// (its fields, a save, the write-only key, Remove the key, a refused save), a failed load and a restored view.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task TheAdminPage_PassesItsTests_InAFakePage()
    {
        var node = NodeRunner.FindNode();
        Assert.SkipWhen(node is null, "Node.js is not on the PATH.");

        using var temp = new TempDirectory();
        var environment = new Dictionary<string, string>
        {
            ["KIT_ADMIN_SCRIPT"] = temp.CreateFile("admin-script.mjs", Scripts.Value.AdminScriptText!),
            ["KIT_PREFIX"] = TrackNamesKit.Options.Prefix
        };
        var run = await NodeRunner.RunAsync(node!, ["--test", Path.Combine(WebTestsFolder, "admin.test.mjs")], environment, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Contains("# fail 0", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("# skipped 0", run.StandardOutput, StringComparison.Ordinal);

        // Every test of the file ran (a skipped file reports "# pass 0").
        var source = await File.ReadAllTextAsync(Path.Combine(WebTestsFolder, "admin.test.mjs"), TestContext.Current.CancellationToken);
        var declared = System.Text.RegularExpressions.Regex.Matches(source, @"(?m)^test\(").Count;
        Assert.Contains("# pass " + declared.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n", run.StandardOutput.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/jf")]
    public async Task AdminScript_IsAnonymousJavaScript_WithTheMvidAsETag(string baseUrl)
    {
        await using var host = await StartAsync(baseUrl);
        var scripts = host.Services.GetRequiredService<EmbeddedScript>();

        using var response = await host.SendAsync(HttpMethod.Get, "/TrackNames/AdminScript");
        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using var current = await host.SendAsync(HttpMethod.Get, "/TrackNames/AdminScript", r => r.Headers.TryAddWithoutValidation("If-None-Match", response.Headers.ETag!.Tag));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("\"" + typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N") + "\"", response.Headers.ETag?.Tag);
        Assert.Equal(scripts.AdminScriptText, new UTF8Encoding(false, true).GetString(body));
        Assert.Equal(HttpStatusCode.NotModified, current.StatusCode);
    }

    [Fact]
    public void EveryHistoryKind_AndWhere_HasItsWordsInTheHistoryTab()
    {
        // A kind without its text would show the raw code ("restore-failed") in History.
        var texts = Resource(typeof(Plugin).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("admin.js.15-texts.js", StringComparison.Ordinal)));
        var kinds = typeof(TrackNames.History.HistoryKinds).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);
        var wheres = typeof(TrackNames.History.HistoryWhere).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);

        Assert.All(kinds, kind => Assert.Contains("'hist.kind." + kind + "':", texts, StringComparison.Ordinal));
        Assert.All(wheres, where => Assert.Contains("'hist.where." + where + "':", texts, StringComparison.Ordinal));
    }

    private static string Stub() => Resource("Jellyfin.Plugin.TrackNames.Configuration.TrackNamesJs.js");

    private static string Resource(string name)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " isn't embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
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
                // The registrator's own descriptors for the kit and the script.
                foreach (var descriptor in registered.Where(d => d.ServiceType == typeof(KitOptions) || d.ServiceType == typeof(KitAbiStatus)
                    || d.ServiceType == typeof(EmbeddedScript) || d.ServiceType == typeof(IEmbeddedScript)))
                {
                    services.Add(descriptor);
                }
            })
            .WithMvc(typeof(TrackNames.Api.TrackNamesController))
            .StartAsync();
    }
}
