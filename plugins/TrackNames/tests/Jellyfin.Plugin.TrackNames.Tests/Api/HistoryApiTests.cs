using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Api;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Jellyfin.Plugin.TrackNames.Api;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Tests.Candidates;
using Jellyfin.Plugin.TrackNames.Tests.Overrides;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Api;

/// <summary>
/// <c>/TrackNames/History</c> through the registrator's services: administrators only; every rename, reset and
/// dismissal made through the API, the newest first, paged and by item; Undo, the way the change was made, and each
/// refusal as a 409 with its code.
/// </summary>
public sealed class HistoryApiTests : IDisposable
{
    private const string History = "/TrackNames/History";
    private static readonly Guid Admin = new("a0000000-0000-0000-0000-000000000001");
    private readonly TempDirectory _temp = new();
    private readonly OverrideFixture.RowRepository _rows = new();
    private readonly Movie _movie;

    public HistoryApiTests()
    {
        var path = _temp.Combine("media", "Gladiator (2000)", "Gladiator (2000).mkv");
        OverrideFixture.WriteFile(path, 8192, OverrideFixture.Written);
        _movie = new Movie { Id = Guid.NewGuid(), Name = "Gladiator", Path = path, Size = 8192, DateModified = OverrideFixture.Written, RunTimeTicks = 93_000_000_000, Container = "mkv" };
        _rows.Set(_movie.Id, OverrideFixture.Gladiator());
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Tracks => "/TrackNames/Items/" + _movie.Id + "/Tracks";

    [Fact]
    public async Task TheRoutes_AnswerAdministratorsOnly()
    {
        await using var host = await StartAsync();
        foreach (var (method, path) in new[] { (HttpMethod.Get, History), (HttpMethod.Post, History + "/" + Guid.NewGuid() + "/Undo") })
        {
            using var anonymous = await host.SendAsync(method, path, _ => { });
            using var user = await host.SendAsync(method, path, As("user"));
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        }
    }

    [Fact]
    public async Task Get_ListsTheChanges_NewestFirst_PagedAndByItem()
    {
        await using var host = await StartAsync();
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary with Ridley Scott"), HttpStatusCode.OK);
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(3, "Commentary with Russell Crowe"), HttpStatusCode.OK);
        await SendAsync(host, HttpMethod.Delete, Tracks + "/2", null, HttpStatusCode.NoContent);
        await host.Services.GetRequiredService<AuditLog>().Record([Other()]);

        using var all = await SendAsync(host, HttpMethod.Get, History, null, HttpStatusCode.OK);
        using var page = await SendAsync(host, HttpMethod.Get, History + "?startIndex=1&limit=1&itemId=" + _movie.Id.ToString("N"), null, HttpStatusCode.OK);

        Assert.Equal(4, all.RootElement.GetProperty("TotalRecordCount").GetInt32());
        var items = all.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(["rename", "reset", "rename", "rename"], items.Select(i => i.GetProperty("Kind").GetString()));
        var reset = items[1];
        Assert.Equal(("Commentary with Ridley Scott", "ENG - DOLBY", 2), (reset.GetProperty("OldName").GetString(), reset.GetProperty("NewName").GetString(), reset.GetProperty("AudioPosition").GetInt32()));
        Assert.Equal(("manual", "jellyfin", "Gladiator", "Gladiator (2000)"), (reset.GetProperty("Source").GetString(), reset.GetProperty("Where").GetString(), reset.GetProperty("ItemName").GetString(), reset.GetProperty("VersionName").GetString()));
        Assert.Equal(Admin.ToString("N"), reset.GetProperty("ChangedBy").GetString());
        Assert.True(reset.GetProperty("Undoable").GetBoolean());
        Assert.Equal("commentary", items[2].GetProperty("NameKind").GetString());

        Assert.Equal((3, 1), (page.RootElement.GetProperty("TotalRecordCount").GetInt32(), page.RootElement.GetProperty("StartIndex").GetInt32()));
        Assert.Equal("Commentary with Russell Crowe", Assert.Single(page.RootElement.GetProperty("Items").EnumerateArray()).GetProperty("NewName").GetString());
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=501")]
    [InlineData("?startIndex=-1")]
    public async Task Get_RefusesABadPage_With400(string query)
    {
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Get, History + query, As("admin"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Undo_PutsTheNameBack_IsAnEntryOfItsOwn_AndOnlyOnce()
    {
        await using var host = await StartAsync();
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary with Ridley Scott"), HttpStatusCode.OK);
        var rename = Log(host).Current().Entries[0];

        using var undo = await SendAsync(host, HttpMethod.Post, History + "/" + rename.Id + "/Undo", null, HttpStatusCode.OK);

        Assert.Equal(("reset", rename.Id.ToString("N")), (undo.RootElement.GetProperty("Kind").GetString(), undo.RootElement.GetProperty("UndoOf").GetString()));
        Assert.Equal("ENG - DOLBY", Titles()[1]);
        using (var tracks = await SendAsync(host, HttpMethod.Get, Tracks, null, HttpStatusCode.OK))
        {
            Assert.False(tracks.RootElement.GetProperty("Tracks")[1].TryGetProperty("Name", out _));
        }

        using var page = await SendAsync(host, HttpMethod.Get, History, null, HttpStatusCode.OK);
        var first = page.RootElement.GetProperty("Items")[0];
        var second = page.RootElement.GetProperty("Items")[1];
        Assert.Equal(undo.RootElement.GetProperty("Id").GetString(), first.GetProperty("Id").GetString());
        Assert.Equal(first.GetProperty("Id").GetString(), second.GetProperty("UndoneBy").GetString());
        Assert.False(second.GetProperty("Undoable").GetBoolean());

        await AssertRefusedAsync(host, rename.Id, UndoRefusals.AlreadyUndone);
        using var unknown = await host.SendAsync(HttpMethod.Post, History + "/" + Guid.NewGuid() + "/Undo", As("admin"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task TwoUndosOfOneEntryAtOnce_OneIsDone_TheOtherIsAlreadyUndone()
    {
        await using var host = await StartAsync();
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary with Ridley Scott"), HttpStatusCode.OK);
        var rename = Log(host).Current().Entries[0];

        for (var round = 0; round < 5; round++)
        {
            var path = History + "/" + rename.Id + "/Undo";
            var answers = await Task.WhenAll(host.SendAsync(HttpMethod.Post, path, As("admin")), host.SendAsync(HttpMethod.Post, path, As("admin")));
            var bodies = await Task.WhenAll(answers.Select(a => a.Content.ReadAsStringAsync(Ct)));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
            Assert.Contains("\"code\":\"" + UndoRefusals.AlreadyUndone + "\"", bodies.Single(b => b.Contains("\"status\":409", StringComparison.Ordinal)), StringComparison.Ordinal);
            foreach (var answer in answers)
            {
                answer.Dispose();
            }

            // Name it again for the next round.
            await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary with Ridley Scott " + round), HttpStatusCode.OK);
            rename = Log(host).Current().Entries[^1];
        }
    }

    [Fact]
    public async Task Undo_AfterALaterRename_Is409_RenamedSince_AndChangesNothing()
    {
        await using var host = await StartAsync();
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary with Ridley Scott"), HttpStatusCode.OK);
        var rename = Log(host).Current().Entries[0];
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Director's Commentary"), HttpStatusCode.OK);

        var message = await AssertRefusedAsync(host, rename.Id, UndoRefusals.RenamedSince);

        Assert.Contains("Director's Commentary", message, StringComparison.Ordinal);
        Assert.Equal("Director's Commentary", Titles()[1]);
        Assert.Equal(2, Log(host).Current().Entries.Count);
    }

    [Fact]
    public async Task Undo_OfTrackNamesOwnChange_OrAChangeInTheFile_Is409()
    {
        await using var host = await StartAsync();
        var system = Other() with { ItemId = _movie.Id, Source = HistorySources.System, Kind = HistoryKinds.Stale };
        var file = Other() with { ItemId = _movie.Id, Where = HistoryWhere.File };
        await Log(host).Record([system, file]);

        Assert.Contains("itself", await AssertRefusedAsync(host, system.Id, UndoRefusals.NotUndoable), StringComparison.Ordinal);
        // A change in the file is undone by a file job, which needs the entry's record of the write.
        Assert.Contains("doesn't say what was written", await AssertRefusedAsync(host, file.Id, UndoRefusals.FileNotAvailable), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dismissals_AreRecorded_TheDismissalCanBeUndone_ItsTakingBackCant_AndMarksItUndone()
    {
        var gladiator = CandidateStoreTests.Candidate("Gladiator", 1);
        var alien = CandidateStoreTests.Candidate("Alien", 2);
        await CandidateStoreTests.NewStore(_temp).SaveScanAsync([gladiator, alien], [], new CandidateScanRecord { Outcome = CandidateScanRecord.Completed }, Ct);
        await using var host = await StartAsync();
        await SendAsync(host, HttpMethod.Post, "/TrackNames/Candidates/Dismiss", "{\"ItemIds\":[\"" + gladiator.ItemId + "\",\"" + alien.ItemId + "\"]}", HttpStatusCode.OK);
        await SendAsync(host, HttpMethod.Post, "/TrackNames/Candidates/" + gladiator.ItemId + "/Dismiss", null, HttpStatusCode.OK);
        var entries = Log(host).Current().Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal((HistoryKinds.Dismiss, (string?)null, (int?)null), (e.Kind, e.Where, e.AudioPosition)));
        Assert.Equal(["Gladiator", "Alien"], entries.Select(e => e.ItemName));

        using var undo = await SendAsync(host, HttpMethod.Post, History + "/" + entries[0].Id + "/Undo", null, HttpStatusCode.OK);
        Assert.Equal("undismiss", undo.RootElement.GetProperty("Kind").GetString());
        Assert.DoesNotContain(host.Services.GetRequiredService<CandidateStore>().Dismissals.Current.Dismissed, d => d.ItemId == gladiator.ItemId);

        await SendAsync(host, HttpMethod.Delete, "/TrackNames/Candidates/" + alien.ItemId + "/Dismiss", null, HttpStatusCode.NoContent);
        await Log(host).FlushAsync();
        var undismiss = Log(host).Current().Entries[^1];
        // Taking a dismissal back (Dismissed's Undo) marks its "Not a commentary" undone, so History offers no Undo for it.
        Assert.Equal((HistoryKinds.Undismiss, (Guid?)entries[1].Id), (undismiss.Kind, undismiss.UndoOf));
        Assert.Equal(undismiss.Id, Log(host).Find(entries[1].Id)!.UndoneBy);
        Assert.Contains("next scan", await AssertRefusedAsync(host, undismiss.Id, UndoRefusals.NotUndoable), StringComparison.Ordinal);
        Assert.Contains("undone already", await AssertRefusedAsync(host, entries[1].Id, UndoRefusals.AlreadyUndone), StringComparison.Ordinal);

        // A dismissal taken back with no entry of its own (an older history, say) is recorded alone, as before.
        await host.Services.GetRequiredService<CandidateStore>().SaveScanAsync([alien], [], new CandidateScanRecord { Outcome = CandidateScanRecord.Completed }, Ct);
        await SendAsync(host, HttpMethod.Post, "/TrackNames/Candidates/" + alien.ItemId + "/Dismiss", null, HttpStatusCode.OK);
        await Log(host).UpdateAsync(d => d with { Entries = d.Entries.Where(e => !(e.Kind == HistoryKinds.Dismiss && e.ItemId == alien.ItemId && e.UndoneBy is null)).ToList() }, Ct);
        await SendAsync(host, HttpMethod.Delete, "/TrackNames/Candidates/" + alien.ItemId + "/Dismiss", null, HttpStatusCode.NoContent);
        await Log(host).FlushAsync();
        Assert.Equal((HistoryKinds.Undismiss, (Guid?)null), (Log(host).Current().Entries[^1].Kind, Log(host).Current().Entries[^1].UndoOf));
    }

    [Fact]
    public async Task Undo_OfADismissal_GivenAgainSince_Is409_AndKeepsTheNewOne()
    {
        var gladiator = CandidateStoreTests.Candidate("Gladiator", 1);
        await using var host = await StartAsync();
        var store = host.Services.GetRequiredService<CandidateStore>();
        await store.SaveScanAsync([gladiator], [], new CandidateScanRecord { Outcome = CandidateScanRecord.Completed }, Ct);
        await SendAsync(host, HttpMethod.Post, "/TrackNames/Candidates/" + gladiator.ItemId + "/Dismiss", null, HttpStatusCode.OK);
        var first = Log(host).Current().Entries[0];
        // Taken back outside the history (the store itself), so the entry isn't marked undone.
        Assert.NotNull(await store.Dismissals.RemoveAsync(gladiator.ItemId, Ct));
        await Task.Delay(20, Ct);
        await store.SaveScanAsync([gladiator], [], new CandidateScanRecord { Outcome = CandidateScanRecord.Completed }, Ct);
        await SendAsync(host, HttpMethod.Post, "/TrackNames/Candidates/" + gladiator.ItemId + "/Dismiss", null, HttpStatusCode.OK);

        Assert.Contains("again since", await AssertRefusedAsync(host, first.Id, UndoRefusals.DismissalChanged), StringComparison.Ordinal);
        Assert.Contains(store.Dismissals.Current.Dismissed, d => d.ItemId == gladiator.ItemId);
    }

    [Fact]
    public async Task TheDiagnostics_CountTheEntries()
    {
        await using var host = await StartAsync();
        await SendAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary"), HttpStatusCode.OK);

        using var body = await SendAsync(host, HttpMethod.Get, "/TrackNames/Admin/Diagnostics", null, HttpStatusCode.OK);

        Assert.Equal(1, body.RootElement.GetProperty("History").GetProperty("Entries").GetInt32());
        Assert.True(File.Exists(Path.Combine(_temp.Path, "tracknames", AuditLog.FileName)));
    }

    public void Dispose() => _temp.Dispose();

    private static AuditLog Log(WebHostHarness host) => host.Services.GetRequiredService<AuditLog>();

    private static HistoryEntry Other() => new()
    {
        Id = Guid.NewGuid(),
        ChangedUtc = DateTime.UtcNow,
        Source = HistorySources.Manual,
        Kind = HistoryKinds.Rename,
        Where = HistoryWhere.Jellyfin,
        ItemId = Guid.NewGuid(),
        AudioPosition = 2,
        NewName = "Elsewhere"
    };

    private static string Rename(int position, string name) => "{\"Tracks\":[{\"AudioPosition\":" + position + ",\"Name\":\"" + name + "\",\"Kind\":\"commentary\"}]}";

    private static Action<HttpRequestMessage> As(string caller) => r =>
    {
        r.Headers.Add(JellyfinAuth.CallerHeader, caller);
        r.Headers.Add(JellyfinAuth.UserIdHeader, Admin.ToString());
    };

    private static async Task<string> AssertRefusedAsync(WebHostHarness host, Guid entryId, string code)
    {
        using var response = await host.SendAsync(HttpMethod.Post, History + "/" + entryId + "/Undo", As("admin"));
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, response.StatusCode + ": " + text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        return body.RootElement.GetProperty("detail").GetString()!;
    }

    private static async Task<JsonDocument> SendAsync(WebHostHarness host, HttpMethod method, string path, string? json, HttpStatusCode expected)
    {
        using var response = await host.SendAsync(method, path, r =>
        {
            As("admin")(r);
            if (json is not null)
            {
                r.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            }
        });
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(expected == response.StatusCode, response.StatusCode + ": " + text);
        return JsonDocument.Parse(text.Length == 0 ? "{}" : text);
    }

    private string?[] Titles()
        => _rows.GetMediaStreams(new MediaStreamQuery { ItemId = _movie.Id })
            .Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => s.Title)
            .ToArray();

    private Task<WebHostHarness> StartAsync()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        host.SetupGet(h => h.CoreStartupHasCompleted).Returns(true);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        var registered = new ServiceCollection();
        registered.AddSingleton<IMediaStreamRepository>(_rows);
        new PluginServiceRegistrator().RegisterServices(registered, host.Object);

        return new WebHostHarness()
            .WithServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(host.Object);
                ServerFakes.Add(services, _temp.Path);
                services.AddSingleton(library.Object);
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
            .WithMvc(typeof(TrackNamesItemsController), typeof(TrackNamesCandidatesController), typeof(TrackNamesHistoryController), typeof(TrackNamesAdminController))
            .StartAsync();
    }
}
