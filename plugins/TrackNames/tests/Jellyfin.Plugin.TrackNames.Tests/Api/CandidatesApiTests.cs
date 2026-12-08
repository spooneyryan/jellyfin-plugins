using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Api;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Jellyfin.Plugin.TrackNames.Api;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tests.Candidates;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Api;

/// <summary>
/// <c>/TrackNames/Candidates</c> through the registrator's services: administrators only; the list paged, highest score
/// first, with each track's reasons; dismissals one at a time or many, kept and never listed again, listed, and taken
/// back.
/// </summary>
public sealed class CandidatesApiTests : IDisposable
{
    private const string Candidates = "/TrackNames/Candidates";
    private static readonly Guid Admin = new("a0000000-0000-0000-0000-000000000001");
    private readonly TempDirectory _temp = new();

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheRoutes_AnswerAdministratorsOnly()
    {
        var gladiator = CandidateStoreTests.Candidate("Gladiator", 1);
        await SeedAsync(gladiator);
        await using var host = await StartAsync();
        var routes = new[]
        {
            (HttpMethod.Get, Candidates),
            (HttpMethod.Post, Candidates + "/" + gladiator.ItemId + "/Dismiss"),
            (HttpMethod.Post, Candidates + "/Dismiss"),
            (HttpMethod.Get, Candidates + "/Dismissed"),
            (HttpMethod.Delete, Candidates + "/" + gladiator.ItemId + "/Dismiss"),
        };
        foreach (var (method, path) in routes)
        {
            using var anonymous = await host.SendAsync(method, path, Body("{\"ItemIds\":[\"" + gladiator.ItemId + "\"]}"));
            using var user = await host.SendAsync(method, path, r => { As("user")(r); Body("{\"ItemIds\":[\"" + gladiator.ItemId + "\"]}")(r); });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        }

        Assert.Empty(Store().Dismissals.Current.Dismissed);
    }

    [Fact]
    public async Task Get_PagesTheCandidates_NewestFirst_WithEachTracksReasons()
    {
        var old = CandidateStoreTests.Candidate("Old", 1);
        var middle = CandidateStoreTests.Candidate("Middle", 2) with
        {
            Tracks =
            [
                new CandidateTrackRecord
                {
                    AudioPosition = 2,
                    StreamIndex = 2,
                    Title = "ENG - DOLBY",
                    Codec = "ac3",
                    Channels = 2,
                    Language = "eng",
                    BitRate = 192_000,
                    Score = 5,
                    Kind = TrackKinds.Commentary,
                    Reasons = [new(CandidateReasons.GenericName, "generic"), new(CandidateReasons.CommentFlag, "flag")]
                }
            ],
            Probe = new ProbeRecord { Outcome = ProbeOutcomes.Ok, Commentary = [2] }
        };
        var newest = CandidateStoreTests.Candidate("Newest", 3);
        await SeedAsync(old, middle, newest);
        await using var host = await StartAsync();

        using var first = await GetAsync(host, "?limit=2");
        using var second = await GetAsync(host, "?startIndex=2&limit=2");

        Assert.Equal(["Newest", "Middle"], Names(first));
        Assert.Equal(["Old"], Names(second));
        Assert.Equal(3, first.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(2, second.RootElement.GetProperty("StartIndex").GetInt32());
        Assert.False(first.RootElement.GetProperty("ScanRunning").GetBoolean());
        var item = first.RootElement.GetProperty("Items")[1];
        Assert.Equal(middle.ItemId.ToString("N"), item.GetProperty("Id").GetString());
        Assert.Equal(middle.File!.Path, item.GetProperty("Path").GetString());
        Assert.Equal("Ok", item.GetProperty("FlagsRead").GetString());
        var track = item.GetProperty("Tracks")[0];
        Assert.Equal((2, "commentary", 5), (track.GetProperty("AudioPosition").GetInt32(), track.GetProperty("Kind").GetString(), track.GetProperty("Score").GetInt32()));
        Assert.Equal(
            [CandidateReasons.GenericName, CandidateReasons.CommentFlag],
            track.GetProperty("Reasons").EnumerateArray().Select(r => r.GetProperty("Code").GetString()));
        Assert.Equal("flag", track.GetProperty("Reasons")[1].GetProperty("Text").GetString());
    }

    [Fact]
    public async Task Get_LeavesOutTheTracksNamedSinceTheScan_AndAnItemWithNoneLeft()
    {
        CandidateTrackRecord Track(int position, int score) => new()
        {
            AudioPosition = position,
            StreamIndex = position,
            Title = "ENG - DOLBY",
            Score = score,
            Reasons = [new(CandidateReasons.GenericName, "generic")]
        };
        var two = CandidateStoreTests.Candidate("Two tracks", 3) with { Score = 4, Tracks = [Track(2, 4), Track(3, 1)] };
        var one = CandidateStoreTests.Candidate("One track", 2) with { Score = 2, Tracks = [Track(2, 2)] };
        var stale = CandidateStoreTests.Candidate("Stale name", 1) with { Score = 1, Tracks = [Track(2, 1)] };
        var middle = CandidateStoreTests.Candidate("Middle", 0) with { Score = 2, Tracks = [Track(2, 2)] };
        await SeedAsync(two, middle, one, stale);
        await using var host = await StartAsync();

        // A name kept in Jellyfin and shown (Applied) takes its track off the list; a stale one, which isn't shown, doesn't.
        OverrideTrackRecord Named(int position, OverrideState state) => new()
        {
            AudioPosition = position,
            Fingerprint = new TrackFingerprint(position, 3, "ac3", 2, "eng", 9_300_000, "ENG - DOLBY", 192_000, 48_000, null, "stereo"),
            Name = "Commentary",
            Kind = TrackKinds.Commentary,
            State = state
        };
        await host.Services.GetRequiredService<OverrideStore>().UpdateAsync(
            d => d
                .WithItem(two.ItemId, new OverrideItemRecord { Name = two.Name, Tracks = [Named(2, OverrideState.Applied)] })
                .WithItem(one.ItemId, new OverrideItemRecord { Name = one.Name, Tracks = [Named(2, OverrideState.Applied)] })
                .WithItem(stale.ItemId, new OverrideItemRecord { Name = stale.Name, Tracks = [Named(2, OverrideState.Stale)] }),
            Ct);

        using var page = await GetAsync(host, string.Empty);

        // Two tracks' score drops from 4 to 1, so it is sorted again: after Middle (2), and before Stale name (1, older).
        Assert.Equal(["Middle", "Two tracks", "Stale name"], Names(page));
        Assert.Equal(3, page.RootElement.GetProperty("TotalRecordCount").GetInt32());
        var item = page.RootElement.GetProperty("Items")[1];
        Assert.Equal(3, Assert.Single(item.GetProperty("Tracks").EnumerateArray()).GetProperty("AudioPosition").GetInt32());
        Assert.Equal(1, item.GetProperty("Score").GetInt32());

        // The store keeps what the scan found: a reset lists the track again.
        Assert.Equal(4, Store().Current.Candidates.Count);
    }

    [Theory]
    [InlineData("?limit=0", "limit")]
    [InlineData("?limit=501", "limit")]
    [InlineData("?startIndex=-1", "startIndex")]
    public async Task Get_RefusesABadPage_WithA400(string query, string field)
    {
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Get, Candidates + query, As("admin"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(field, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_BeforeTheFirstScan_IsAnEmptyList()
    {
        await using var host = await StartAsync();

        using var page = await GetAsync(host, string.Empty);

        Assert.Equal(0, page.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(JsonValueKind.Array, page.RootElement.GetProperty("Items").ValueKind);
    }

    [Fact]
    public async Task Dismiss_TakesTheItemOffTheList_KeepsWho_AndASecondIsNoChange()
    {
        var gladiator = CandidateStoreTests.Candidate("Gladiator", 1);
        await SeedAsync(gladiator, CandidateStoreTests.Candidate("Alien", 2));
        await using var host = await StartAsync();
        var path = Candidates + "/" + gladiator.ItemId + "/Dismiss";

        using var first = await host.SendAsync(HttpMethod.Post, path, As("admin"));
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync(Ct));
        using var second = await host.SendAsync(HttpMethod.Post, path, As("admin"));
        using var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync(Ct));
        using var page = await GetAsync(host, string.Empty);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.False(firstBody.RootElement.GetProperty("AlreadyDismissed").GetBoolean());
        Assert.Equal("Gladiator", firstBody.RootElement.GetProperty("Name").GetString());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(secondBody.RootElement.GetProperty("AlreadyDismissed").GetBoolean());
        Assert.Equal(["Alien"], Names(page));
        Assert.Equal(1, page.RootElement.GetProperty("DismissedCount").GetInt32());
        Assert.Equal(Admin, Assert.Single(Store().Dismissals.Current.Dismissed).DismissedBy);
    }

    [Fact]
    public async Task DismissMany_DismissesASelection_AndNamesTheIdsNotOnTheList()
    {
        var (a, b, c) = (CandidateStoreTests.Candidate("A", 1), CandidateStoreTests.Candidate("B", 2), CandidateStoreTests.Candidate("C", 3));
        await SeedAsync(a, b, c);
        await using var host = await StartAsync();
        var unknown = Guid.NewGuid();

        using var response = await host.SendAsync(HttpMethod.Post, Candidates + "/Dismiss", r => { As("admin")(r); Body($"{{\"ItemIds\":[\"{a.ItemId}\",\"{b.ItemId}\",\"{unknown}\"]}}")(r); });
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        using var page = await GetAsync(host, string.Empty);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.RootElement.GetProperty("Items").GetArrayLength());
        Assert.Equal(unknown.ToString("N"), Assert.Single(body.RootElement.GetProperty("NotFound").EnumerateArray()).GetString());
        Assert.Equal(["C"], Names(page));
        Assert.Equal(2, page.RootElement.GetProperty("DismissedCount").GetInt32());
    }

    [Theory]
    [InlineData("{\"ItemIds\":[]}")]
    [InlineData("{}")]
    public async Task DismissMany_WithoutIds_Is400(string json)
    {
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, Candidates + "/Dismiss", r => { As("admin")(r); Body(json)(r); });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DismissMany_MoreThan500_Is400()
    {
        await using var host = await StartAsync();
        var ids = string.Join(",", Enumerable.Range(0, 501).Select(_ => "\"" + Guid.NewGuid() + "\""));

        using var response = await host.SendAsync(HttpMethod.Post, Candidates + "/Dismiss", r => { As("admin")(r); Body("{\"ItemIds\":[" + ids + "]}")(r); });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("500", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDismissedList_IsPagedLatestFirst_AndADismissalCanBeTakenBack()
    {
        var (a, b) = (CandidateStoreTests.Candidate("A", 1), CandidateStoreTests.Candidate("B", 2));
        await SeedAsync(a, b);
        await using var host = await StartAsync();
        using (await host.SendAsync(HttpMethod.Post, Candidates + "/" + a.ItemId + "/Dismiss", As("admin")))
        {
        }

        using (await host.SendAsync(HttpMethod.Post, Candidates + "/" + b.ItemId + "/Dismiss", As("admin")))
        {
        }

        using var list = await GetJsonAsync(host, Candidates + "/Dismissed?limit=1");
        using var undo = await host.SendAsync(HttpMethod.Delete, Candidates + "/" + a.ItemId + "/Dismiss", As("admin"));
        using var again = await host.SendAsync(HttpMethod.Delete, Candidates + "/" + a.ItemId + "/Dismiss", As("admin"));
        using var after = await GetJsonAsync(host, Candidates + "/Dismissed");

        Assert.Equal(2, list.RootElement.GetProperty("TotalRecordCount").GetInt32());
        var item = Assert.Single(list.RootElement.GetProperty("Items").EnumerateArray());
        Assert.Equal(("B", b.File!.Path), (item.GetProperty("Name").GetString(), item.GetProperty("Path").GetString()));
        Assert.Equal(Admin.ToString("N"), item.GetProperty("DismissedBy").GetString());
        Assert.Equal(HttpStatusCode.NoContent, undo.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal(["B"], after.RootElement.GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Name").GetString()!).ToArray());
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?startIndex=-1")]
    public async Task TheDismissedList_RefusesABadPage_WithA400(string query)
    {
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Get, Candidates + "/Dismissed" + query, As("admin"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("b0000000-0000-0000-0000-000000000009")]
    public async Task Dismiss_AnItemNotOnTheList_Is404(string id)
    {
        await SeedAsync(CandidateStoreTests.Candidate("Gladiator", 1));
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, Candidates + "/" + id + "/Dismiss", As("admin"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(Store().Dismissals.Current.Dismissed);
    }

    [Fact]
    public async Task TheDiagnostics_CountTheCandidates()
    {
        await SeedAsync(CandidateStoreTests.Candidate("Gladiator", 1));
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Get, "/TrackNames/Admin/Diagnostics", As("admin"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

        var entry = body.RootElement.GetProperty("Candidates");
        Assert.Equal(1, entry.GetProperty("Candidates").GetInt32());
        Assert.Equal(0, entry.GetProperty("Dismissed").GetInt32());
        Assert.False(entry.GetProperty("ScanRunning").GetBoolean());
    }

    public void Dispose() => _temp.Dispose();

    private static string[] Names(JsonDocument page) => page.RootElement.GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Name").GetString()!).ToArray();

    private static Action<HttpRequestMessage> As(string caller) => r =>
    {
        r.Headers.Add(JellyfinAuth.CallerHeader, caller);
        r.Headers.Add(JellyfinAuth.UserIdHeader, Admin.ToString());
    };

    private static Action<HttpRequestMessage> Body(string json) => r => r.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonDocument> GetJsonAsync(WebHostHarness host, string path)
    {
        using var response = await host.SendAsync(HttpMethod.Get, path, As("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<JsonDocument> GetAsync(WebHostHarness host, string query)
    {
        using var response = await host.SendAsync(HttpMethod.Get, Candidates + query, As("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private CandidateStore Store() => CandidateStoreTests.NewStore(_temp);

    private Task SeedAsync(params CandidateRecord[] candidates)
        => Store().SaveScanAsync(candidates, [], new CandidateScanRecord { Outcome = CandidateScanRecord.Completed }, Ct);

    private Task<WebHostHarness> StartAsync()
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
                ServerFakes.Add(services, _temp.Path);
                foreach (var descriptor in registered.Where(d => d.ServiceType != typeof(Microsoft.Extensions.Hosting.IHostedService)))
                {
                    services.Add(descriptor);
                }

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
            .WithMvc(typeof(TrackNamesCandidatesController), typeof(TrackNamesAdminController))
            .StartAsync();
    }
}
