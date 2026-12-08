using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Api;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Jellyfin.Plugin.TrackNames.Api;
using Jellyfin.Plugin.TrackNames.Configuration;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Api;

/// <summary>
/// <c>GET</c> and <c>POST /TrackNames/Admin/Settings</c> and <c>GET /TrackNames/Admin/Diagnostics</c> through the
/// registrator's services, with Jellyfin's JSON options: administrators only, a save's 400s, and no answer ever holding
/// the Anthropic API key.
/// </summary>
public sealed class SettingsApiTests
{
    private const string Settings = "/TrackNames/Admin/Settings";
    private const string Diagnostics = "/TrackNames/Admin/Diagnostics";
    private const string Key = "sk-ant-api03-test-key-0123456789";
    private static readonly Guid Admin = new("a0000000-0000-0000-0000-000000000001");

    [Fact]
    public async Task TheAdminRoutes_AnswerAdministratorsOnly()
    {
        var store = new Store(new PluginConfiguration());
        await using var host = await StartAsync(store);
        foreach (var (method, path) in new[] { (HttpMethod.Get, Settings), (HttpMethod.Post, Settings), (HttpMethod.Get, Diagnostics) })
        {
            using var anonymous = await host.SendAsync(method, path, Body("{}"));
            using var user = await host.SendAsync(method, path, r => { As("user")(r); Body("{}")(r); });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        }

        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task GetSettings_GivesEveryField_AndOfTheKeyOnlyWhetherOneIsSet()
    {
        await using var host = await StartAsync(new Store(new PluginConfiguration { AnthropicApiKey = Key }));

        using var response = await host.SendAsync(HttpMethod.Get, Settings, As("admin"));
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Key, text, StringComparison.Ordinal);
        Assert.True(body.RootElement.GetProperty("AnthropicApiKeySet").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("AnthropicApiKey", out _));
        Assert.Equal(
            [
                "EnableContextMenu", "MkvToolNixFolder", "SetCommentaryFlag", "NamePattern", "GenericNameWords", "CandidateScanSchedule",
                "AnthropicApiKeySet", "Model", "MaxSearchesPerItem", "MonthlyCapUsd", "AutoApply",
                "AutoApplyTarget", "AutoApplyMinConfidence", "EnableWebUi", "ReportWebAnchorProblems",
            ],
            body.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Weekly", body.RootElement.GetProperty("CandidateScanSchedule").GetString());
        Assert.Equal(10m, body.RootElement.GetProperty("MonthlyCapUsd").GetDecimal());
    }

    [Fact]
    public async Task PostSettings_SetsAndRemovesTheKey_AndNoAnswerHoldsIt()
    {
        var store = new Store(new PluginConfiguration());
        await using var host = await StartAsync(store);

        var set = await Post(host, "{\"AnthropicApiKey\":\"" + Key + "\",\"MaxSearchesPerItem\":5,\"CandidateScanSchedule\":\"manual\"}");
        Assert.Equal(HttpStatusCode.OK, set.Status);
        Assert.DoesNotContain(Key, set.Text, StringComparison.Ordinal);
        Assert.Contains("\"AnthropicApiKeySet\":true", set.Text, StringComparison.Ordinal);
        Assert.Contains("\"CandidateScanSchedule\":\"Manual\"", set.Text, StringComparison.Ordinal);
        Assert.Equal(Key, store.Current.AnthropicApiKey);
        Assert.Equal(5, store.Current.MaxSearchesPerItem);

        // The diagnostics say a key is set, never which.
        using var diagnostics = await host.SendAsync(HttpMethod.Get, Diagnostics, As("admin"));
        var described = await diagnostics.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, diagnostics.StatusCode);
        Assert.DoesNotContain(Key, described, StringComparison.Ordinal);
        using (var json = JsonDocument.Parse(described))
        {
            Assert.True(json.RootElement.GetProperty("Settings").GetProperty("AnthropicApiKeySet").GetBoolean());
            Assert.True(json.RootElement.GetProperty("Abi").GetProperty("Active").GetBoolean());
        }

        var removed = await Post(host, "{\"ClearAnthropicApiKey\":true}");
        Assert.Contains("\"AnthropicApiKeySet\":false", removed.Text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, store.Current.AnthropicApiKey);
    }

    [Theory]
    [InlineData("{\"MaxSearchesPerItem\":50}", "MaxSearchesPerItem")]
    [InlineData("{\"AnthropicApiKey\":\"sk-ant with space\"}", "AnthropicApiKey")]
    [InlineData("{\"AutoApplyTarget\":\"Somewhere\"}", "AutoApplyTarget")]
    public async Task PostSettings_RefusesAValue_WithA400ThatSaysWhich_AndSavesNothing(string json, string field)
    {
        var store = new Store(new PluginConfiguration { AnthropicApiKey = Key });
        await using var host = await StartAsync(store);

        var answer = await Post(host, json);

        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Contains(field, answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant", answer.Text, StringComparison.Ordinal);
        Assert.Equal(0, store.Saves);
    }

    private static Action<HttpRequestMessage> As(string caller) => r =>
    {
        r.Headers.Add(JellyfinAuth.CallerHeader, caller);
        r.Headers.Add(JellyfinAuth.UserIdHeader, Admin.ToString());
    };

    private static Action<HttpRequestMessage> Body(string json) => r => r.Content = new StringContent(json, Encoding.UTF8, "application/json");

    private static async Task<(HttpStatusCode Status, string Text)> Post(WebHostHarness host, string json)
    {
        using var response = await host.SendAsync(HttpMethod.Post, Settings, r => { As("admin")(r); Body(json)(r); });
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static Task<WebHostHarness> StartAsync(Store store)
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        host.SetupGet(h => h.CoreStartupHasCompleted).Returns(true);
        var registered = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(registered, host.Object);

        return new WebHostHarness()
            .WithServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(host.Object);
                ServerFakes.Add(services);
                foreach (var descriptor in registered.Where(d => d.ServiceType != typeof(IPluginConfigurationProvider)))
                {
                    services.Add(descriptor);
                }

                services.AddSingleton<IPluginConfigurationProvider>(store);
                services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o =>
                {
                    var jellyfin = JsonDefaults.PascalCaseOptions;
                    o.JsonSerializerOptions.DefaultIgnoreCondition = jellyfin.DefaultIgnoreCondition;
                    o.JsonSerializerOptions.PropertyNamingPolicy = jellyfin.PropertyNamingPolicy;
                    o.JsonSerializerOptions.Converters.Clear();
                    foreach (var converter in jellyfin.Converters)
                    {
                        o.JsonSerializerOptions.Converters.Add(converter);
                    }
                });
            })
            .WithMvc(typeof(TrackNamesController), typeof(TrackNamesAdminController))
            .StartAsync();
    }

    private sealed class Store(PluginConfiguration current) : IPluginConfigurationProvider
    {
        public PluginConfiguration Current { get; private set; } = current;

        public int Saves { get; private set; }

        public PluginConfiguration GetConfiguration() => Current;

        public void Save(PluginConfiguration configuration)
        {
            Current = configuration;
            Saves++;
        }
    }
}
