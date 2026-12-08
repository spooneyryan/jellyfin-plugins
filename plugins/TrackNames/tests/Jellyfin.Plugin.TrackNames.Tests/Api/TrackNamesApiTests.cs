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
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Api;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tests.Files;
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
/// <c>/TrackNames/Items/{id}/Tracks</c> and <c>/TrackNames/Items/Menu</c> through the registrator's services, with the
/// decorator around a stream repository: administrators only; an item's tracks with their kept names; names saved in
/// Jellyfin (the target "file" not yet), checked, and reset; which items the item menu's entry is for.
/// </summary>
public sealed class TrackNamesApiTests : IDisposable
{
    private static readonly Guid Admin = new("a0000000-0000-0000-0000-000000000001");
    private readonly TempDirectory _temp = new();
    private readonly OverrideFixture.RowRepository _rows = new();
    private readonly Movie _movie;
    private readonly System.Collections.Generic.Dictionary<Guid, MediaBrowser.Controller.Entities.BaseItem> _others = [];

    public TrackNamesApiTests()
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
        var routes = new[] { (HttpMethod.Get, Tracks), (HttpMethod.Post, Tracks), (HttpMethod.Delete, Tracks + "/2") };
        foreach (var (method, path) in routes)
        {
            using var anonymous = await host.SendAsync(method, path, Body(Rename(2, "Commentary")));
            using var user = await host.SendAsync(method, path, r => { As("user")(r); Body(Rename(2, "Commentary"))(r); });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        }

        Assert.Equal("ENG - DOLBY", Titles()[1]);
    }

    [Fact]
    public async Task Get_ListsTheAudioTracks_WithTheFilesTitles()
    {
        await using var host = await StartAsync();

        using var body = await JsonAsync(host, HttpMethod.Get, Tracks, null, HttpStatusCode.OK);

        Assert.Equal(_movie.Path, body.RootElement.GetProperty("Path").GetString());
        var tracks = body.RootElement.GetProperty("Tracks").EnumerateArray().ToArray();
        Assert.Equal([1, 2, 3], tracks.Select(t => t.GetProperty("AudioPosition").GetInt32()));
        Assert.Equal("ENG - DOLBY", tracks[1].GetProperty("Title").GetString());
        Assert.Equal("ac3", tracks[1].GetProperty("Codec").GetString());
        Assert.True(tracks[1].GetProperty("InFile").GetBoolean());
    }

    [Fact]
    public async Task Get_SaysWhatWritingTheFileCouldDo()
    {
        await using var host = await StartAsync();

        using var body = await JsonAsync(host, HttpMethod.Get, Tracks, null, HttpStatusCode.OK);

        var files = body.RootElement.GetProperty("FileWrite");
        Assert.Equal(("mkv", true), (files.GetProperty("Container").GetString(), files.GetProperty("Available").GetBoolean()));
        Assert.Empty(files.GetProperty("Refusals").EnumerateArray());
        var tools = files.GetProperty("MkvToolNix");
        Assert.Equal((true, "setting", "96.0"), (tools.GetProperty("Found").GetBoolean(), tools.GetProperty("FoundIn").GetString(), tools.GetProperty("Version").GetString()));

        _movie.Path = Path.Combine(_temp.Path, "unmounted", "Gladiator (2000).mkv");
        using var missing = await JsonAsync(host, HttpMethod.Get, Tracks, null, HttpStatusCode.OK);
        var refusal = Assert.Single(missing.RootElement.GetProperty("FileWrite").GetProperty("Refusals").EnumerateArray());
        Assert.Equal(FileRefusals.NotInLibraryFolder, refusal.GetProperty("Code").GetString());
        Assert.False(missing.RootElement.GetProperty("FileWrite").GetProperty("Available").GetBoolean());
    }

    [Fact]
    public async Task Post_KeepsTheName_InTheRows_AndTheStore_AndAProbeKeepsIt()
    {
        await using var host = await StartAsync();

        using var body = await JsonAsync(host, HttpMethod.Post, Tracks, "{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"  Commentary with Ridley Scott \",\"Kind\":\"commentary\",\"Target\":\"jellyfin\"},{\"AudioPosition\":3,\"Name\":\"\"}]}", HttpStatusCode.OK);

        var track = body.RootElement.GetProperty("Tracks")[1];
        Assert.Equal("Commentary with Ridley Scott", track.GetProperty("Name").GetString());
        Assert.Equal("Commentary with Ridley Scott", track.GetProperty("Title").GetString());
        Assert.Equal("ENG - DOLBY", track.GetProperty("FileTitle").GetString());
        Assert.Equal(("commentary", "Applied", "manual"), (track.GetProperty("Kind").GetString(), track.GetProperty("State").GetString(), track.GetProperty("Source").GetString()));
        Assert.Equal(Admin.ToString("N"), track.GetProperty("ChangedBy").GetString());
        Assert.False(body.RootElement.GetProperty("Tracks")[2].TryGetProperty("Name", out _));
        Assert.Equal(new string?[] { null, "Commentary with Ridley Scott", "ENG - DOLBY" }, Titles());
        Assert.True(File.Exists(Path.Combine(_temp.Path, "tracknames", OverrideStore.FileName)));

        host.Services.GetRequiredService<IMediaStreamRepository>().SaveMediaStreams(_movie.Id, OverrideFixture.Gladiator(), Ct);

        Assert.Equal("Commentary with Ridley Scott", Titles()[1]);
    }

    [Theory]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":1,\"Name\":\"Main\",\"Target\":\"file\"},{\"AudioPosition\":2,\"Name\":\"Commentary\"}]}", "same target")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"Commentary\",\"Target\":\"disk\"}]}", "target")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"AC/DC\"}]}", "/")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"Two\\nlines\"}]}", "one line")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"Commentary\",\"Kind\":\"main\"}]}", "commentary")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":0,\"Name\":\"Commentary\"}]}", "AudioPosition")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"A\"},{\"AudioPosition\":2,\"Name\":\"B\"}]}", "twice")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":9,\"Name\":\"Commentary\"}]}", "no audio track 9")]
    [InlineData("{\"Tracks\":[]}", "Tracks")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\" \",\"Kind\":\"commentary\"}]}", "a kind needs a name")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"\u200B\"}]}", "at least one letter")]
    [InlineData("{\"Tracks\":[{\"AudioPosition\":2,\"Name\":\"Commentary\u202E\"}]}", "text-direction")]
    public async Task Post_RefusesWhatItCantTake_With400_AndSavesNothing(string json, string says)
    {
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, Tracks, r => { As("admin")(r); Body(json)(r); });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(says, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, Titles());
        Assert.Null(host.Services.GetRequiredService<OverrideStore>().Find(_movie.Id));
    }

    [Fact]
    public async Task AShortcut_IsRefused_With400()
    {
        _movie.Path = Path.ChangeExtension(_movie.Path, ".strm");
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, Tracks, r => { As("admin")(r); Body(Rename(2, "Commentary"))(r); });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(".strm", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Null(host.Services.GetRequiredService<OverrideStore>().Find(_movie.Id));
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, Titles());
    }

    [Fact]
    public async Task AnUnknownItem_Is404()
    {
        await using var host = await StartAsync();
        var other = "/TrackNames/Items/" + Guid.NewGuid() + "/Tracks";

        using var get = await host.SendAsync(HttpMethod.Get, other, As("admin"));
        using var post = await host.SendAsync(HttpMethod.Post, other, r => { As("admin")(r); Body(Rename(2, "Commentary"))(r); });

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task Delete_PutsTheFilesTitleBack_ThenIs404()
    {
        await using var host = await StartAsync();
        using (await JsonAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary"), HttpStatusCode.OK))
        {
        }

        using var reset = await host.SendAsync(HttpMethod.Delete, Tracks + "/2", As("admin"));
        using var again = await host.SendAsync(HttpMethod.Delete, Tracks + "/2", As("admin"));

        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, Titles());
        await host.Services.GetRequiredService<OverrideStore>().FlushAsync();
        Assert.Null(host.Services.GetRequiredService<OverrideStore>().Find(_movie.Id));
    }

    [Fact]
    public async Task TheDiagnostics_SayTheDecoratorIsActive_AndCountTheNames()
    {
        await using var host = await StartAsync();
        host.Services.GetRequiredService<IMediaStreamRepository>(); // Jellyfin makes it at startup.
        using (await JsonAsync(host, HttpMethod.Post, Tracks, Rename(2, "Commentary"), HttpStatusCode.OK))
        {
        }

        using var body = await JsonAsync(host, HttpMethod.Get, "/TrackNames/Admin/Diagnostics", null, HttpStatusCode.OK);

        var entry = body.RootElement.GetProperty("Overrides");
        Assert.True(entry.GetProperty("Decorator").GetProperty("Active").GetBoolean());
        Assert.Equal((1, 1, 0, 0), (entry.GetProperty("Items").GetInt32(), entry.GetProperty("Applied").GetInt32(), entry.GetProperty("Stale").GetInt32(), entry.GetProperty("Orphaned").GetInt32()));
    }

    [Fact]
    public async Task Menu_AnswersAdministratorsOnly()
    {
        await using var host = await StartAsync();
        var path = "/TrackNames/Items/Menu?ids=" + _movie.Id.ToString("N");

        using var anonymous = await host.SendAsync(HttpMethod.Get, path);
        using var user = await host.SendAsync(HttpMethod.Get, path, As("user"));

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
    }

    [Fact]
    public async Task Menu_WithNoIds_GivesTheEntrysSettings_AndNoItems()
    {
        await using var host = await StartAsync();

        using var body = await JsonAsync(host, HttpMethod.Get, "/TrackNames/Items/Menu", null, HttpStatusCode.OK);

        Assert.True(body.RootElement.GetProperty("EnableContextMenu").GetBoolean());
        Assert.Equal(PluginConfiguration.DefaultNamePattern, body.RootElement.GetProperty("NamePattern").GetString());
        Assert.Empty(body.RootElement.GetProperty("Items").EnumerateArray());
    }

    [Fact]
    public async Task Menu_SaysForEachItem_WhetherItsTracksCanBeRenamed_AndWhyNot()
    {
        var silent = new Movie { Id = Guid.NewGuid(), Name = "Silent", Path = _temp.Combine("media", "Silent.mkv"), Container = "mkv" };
        _rows.Set(silent.Id, [OverrideFixture.Gladiator()[0]]);
        var shortcut = new Movie { Id = Guid.NewGuid(), Name = "Stream", Path = _temp.Combine("media", "Stream.strm") };
        var missing = new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), Name = "Missing", IsVirtualItem = true };
        var series = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Name = "A series" };
        foreach (var item in new MediaBrowser.Controller.Entities.BaseItem[] { silent, shortcut, missing, series })
        {
            _others[item.Id] = item;
        }

        var unknown = Guid.NewGuid();
        await using var host = await StartAsync();
        var ids = new[] { _movie.Id, silent.Id, shortcut.Id, missing.Id, series.Id, unknown };

        using var body = await JsonAsync(host, HttpMethod.Get, "/TrackNames/Items/Menu?ids=" + string.Join(",", ids.Select(i => i.ToString("N"))) + "," + _movie.Id, null, HttpStatusCode.OK);

        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(ids, items.Select(i => Guid.Parse(i.GetProperty("ItemId").GetString()!)));
        Assert.True(items[0].GetProperty("Eligible").GetBoolean());
        Assert.Equal(3, items[0].GetProperty("AudioTracks").GetInt32());
        Assert.False(items[0].TryGetProperty("Code", out _));
        Assert.Equal(
            ["NoAudio", "Shortcut", "NoFile", "NotVideo", "NotFound"],
            items.Skip(1).Select(i => i.GetProperty("Code").GetString()));
        Assert.All(items.Skip(1), i => Assert.False(i.GetProperty("Eligible").GetBoolean()));
        Assert.All(items.Skip(1), i => Assert.False(string.IsNullOrWhiteSpace(i.GetProperty("Reason").GetString())));
    }

    [Theory]
    [InlineData("?ids=not-an-id", "not-an-id")]
    [InlineData("?ids=00000000-0000-0000-0000-000000000000", "00000000")]
    [InlineData("?ids=a&ids=b", "once")]
    public async Task Menu_RefusesIdsItCantRead_With400(string query, string says)
    {
        await using var host = await StartAsync();

        using var response = await host.SendAsync(HttpMethod.Get, "/TrackNames/Items/Menu" + query, As("admin"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(says, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public void Menu_AsksAbout100ItemsAtMost_EachOnce_InTheOrderGiven()
    {
        var ids = Enumerable.Range(0, TrackNamesItemsController.MaxMenuIds).Select(_ => Guid.NewGuid()).ToArray();

        Assert.Equal(ids, TrackNamesItemsController.ParseIds(string.Join(" , ", ids) + ",,"));
        Assert.Equal([ids[0], ids[1]], TrackNamesItemsController.ParseIds(ids[0] + "," + ids[1].ToString("N") + "," + ids[0].ToString("N")));
        Assert.Empty(TrackNamesItemsController.ParseIds(null));
        Assert.Empty(TrackNamesItemsController.ParseIds(" , "));
        var tooMany = Assert.Throws<Kit.Api.PluginException>(() => TrackNamesItemsController.ParseIds(string.Join(",", ids.Append(Guid.NewGuid()))));
        Assert.Contains("100 items at most", tooMany.Message, StringComparison.Ordinal);
    }

    public void Dispose() => _temp.Dispose();

    private static string Rename(int position, string name) => "{\"Tracks\":[{\"AudioPosition\":" + position + ",\"Name\":\"" + name + "\"}]}";

    private static Action<HttpRequestMessage> As(string caller) => r =>
    {
        r.Headers.Add(JellyfinAuth.CallerHeader, caller);
        r.Headers.Add(JellyfinAuth.UserIdHeader, Admin.ToString());
    };

    private static Action<HttpRequestMessage> Body(string json) => r => r.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonDocument> JsonAsync(WebHostHarness host, HttpMethod method, string path, string? json, HttpStatusCode expected)
    {
        using var response = await host.SendAsync(method, path, r =>
        {
            As("admin")(r);
            if (json is not null)
            {
                Body(json)(r);
            }
        });
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(expected == response.StatusCode, response.StatusCode + ": " + text);
        return JsonDocument.Parse(text);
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
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => id == _movie.Id ? _movie : (_others.TryGetValue(id, out var other) ? other : null));
        library.Setup(l => l.GetVirtualFolders()).Returns([new VirtualFolderInfo { Locations = [_temp.Combine("media")] }]);
        var tools = _temp.Combine("tools");
        FakeVersionRunner.Install(tools);
        var settings = new Mock<IPluginConfigurationProvider>();
        settings.Setup(c => c.GetConfiguration()).Returns(new PluginConfiguration { MkvToolNixFolder = tools });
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
                foreach (var descriptor in registered.Where(d => d.ServiceType != typeof(Microsoft.Extensions.Hosting.IHostedService) && d.ServiceType != typeof(IPluginConfigurationProvider)))
                {
                    services.Add(descriptor);
                }

                // The settings this test gives, not Plugin.Instance's: another test class running alongside may have loaded a
                // plugin with other settings (the entry off, another name pattern).
                services.AddSingleton(settings.Object);

                // MKVToolNix as the folder set in Settings, answering --version without running anything.
                services.AddSingleton(_ => new MkvToolNixLocator(settings.Object, new FakeVersionRunner(), new ListLogger(), [tools]));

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
            .WithMvc(typeof(TrackNamesItemsController), typeof(TrackNamesAdminController))
            .StartAsync();
    }
}
