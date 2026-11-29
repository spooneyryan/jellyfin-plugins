using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Bookmarks.Configuration;
using Jellyfin.Plugin.Bookmarks.Storage;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.Kit.Web.Pages;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Bookmarks.Services;

/// <summary>
/// The developer demos of the shared kit: small admin-only features that exercise the kit's item identity,
/// library-change monitor, record lifecycle, users and data services and page hosting through Bookmarks, for the
/// sandbox probes in <c>scripts/</c> and for the tests. Compiled only into a build with <c>IncludeKitDemos</c>
/// (see <c>plugins/Bookmarks/KitDemos.props</c>: a Debug build by default, never the packaged Release build). Each demo is
/// also behind its own setting, off by default and not on the settings page.
/// </summary>
internal static class KitDemoServices
{
    /// <summary>The key of the first page of the page-hosting demo (<c>#/jfbm-demo-a</c>).</summary>
    public const string DemoPageA = "demo-a";

    /// <summary>The key of the second page of the page-hosting demo (<c>#/jfbm-demo-b</c>).</summary>
    public const string DemoPageB = "demo-b";

    /// <summary>
    /// Gets the two pages of the page-hosting demo (<c>Web/js/60-pagedemo.js</c>), on only while <c>EnablePageDemo</c> is
    /// (page B also needs <c>EnableDemoPageB</c>). They come after the user pages in <c>KitOptions.Pages</c>.
    /// </summary>
    /// <param name="configuration">Reads the plugin's settings.</param>
    /// <returns>The demo's pages.</returns>
    public static IEnumerable<KitPage> Pages(Func<IServiceProvider, PluginConfiguration> configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        yield return new KitPage(DemoPageA, "Demo page A", "video_library", "DemoAPage") { IsEnabled = services => configuration(services).EnablePageDemo };
        yield return new KitPage(DemoPageB, "Demo page B", "collections_bookmark", "DemoBPage")
        {
            IsEnabled = services => configuration(services) is { EnablePageDemo: true, EnableDemoPageB: true }
        };
    }

    /// <summary>
    /// Registers the identity demo (<c>EnableIdentityDemo</c>, <c>/Bookmarks/Admin/IdentityDemo</c>). Call after
    /// <c>AddKitIdentity</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static void AddIdentityDemo(IServiceCollection services)
    {
        services.AddSingleton<IBookmarkIdentityDemo>(provider => new BookmarkIdentityDemo(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.GetRequiredService<ILibraryManager>(),
            provider.GetRequiredService<IdentityResolver>(),
            provider.GetRequiredService<MoveJournalReader>()));
    }

    /// <summary>
    /// Registers the library-change demo (<c>EnableLibraryChangeDemo</c>, <c>/Bookmarks/Admin/LibraryChangeDemo</c>) as a
    /// library-change consumer. Call after <c>AddKitLibraryChanges</c>. While its setting is off it takes no change.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static void AddLibraryChangeDemo(IServiceCollection services)
    {
        services.AddSingleton(provider => new BookmarkLibraryChangeDemo(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.GetRequiredService<ILibraryManager>()));
        services.AddKitLibraryConsumer<BookmarkLibraryChangeDemo>();
        services.AddSingleton<IBookmarkLibraryChangeDemo>(provider => provider.GetRequiredService<BookmarkLibraryChangeDemo>());
    }

    /// <summary>
    /// Registers the user data demo (<c>EnableUserDataDemo</c>, <c>/Bookmarks/Admin/UserDataDemo</c>, the store
    /// <c>userdata-demo.json</c>) as a user-data owner, after Bookmarks' own. While its setting is off it holds nothing.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="applicationHost">The server.</param>
    public static void AddUserDataDemo(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton(provider => new UserDataDemoOwner(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.GetRequiredService<BookmarkPaths>().UserDataDemoFile,
            provider.KitLogger(KitLogComponents.Storage)));
        services.AddKitUserDataOwner<UserDataDemoOwner>();
        services.AddSingleton<IBookmarkUserDataDemo>(provider => new BookmarkUserDataDemo(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.GetRequiredService<UserDataDemoOwner>(),
            provider.GetRequiredService<UserReconciler>(),
            provider.GetRequiredService<IUserManager>(),
            applicationHost,
            provider.PluginLogger<BookmarkUserDataDemo>()));
    }

    /// <summary>
    /// Registers the library demo (<c>EnableLibraryDemo</c>, <c>/Bookmarks/Admin/LibraryDemo</c>, the store
    /// <c>library-demo.json</c>) as a record owner and library consumer. Call before Bookmarks' identity service is
    /// registered: while the demo is on it is then the first owner and consumer, so its sandbox checks see its records
    /// detached by its own consumer before the verify sweep. While its setting is off it takes no change and the kit
    /// leaves it alone, so the order changes nothing.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="applicationHost">The server.</param>
    public static void AddLibraryDemo(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton(provider => new LibraryDemoRecords(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.GetRequiredService<ILibraryManager>(),
            () => provider.GetRequiredService<AttachedRecordVerifier>(),
            () => provider.GetRequiredService<DetachedRecords>(),
            provider.GetRequiredService<BookmarkPaths>().LibraryDemoFile,
            provider.KitLogger(KitLogComponents.Storage),
            provider.KitClock()));

        // The kit creates each record owner and consumer on its own, so a demo that can't be created never stops the bookmarks'.
        services.AddKitRecordOwner<LibraryDemoRecords>();
        services.AddKitLibraryConsumer<LibraryDemoRecords>();
        services.AddSingleton<IBookmarkLibraryDemo>(provider => new BookmarkLibraryDemo(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.GetRequiredService<ILibraryManager>(),
            provider.GetRequiredService<IUserManager>(),
            provider.GetRequiredService<IUserDataManager>(),
            provider.GetRequiredService<LibraryDemoRecords>(),
            provider.GetRequiredService<AttachedRecordVerifier>(),
            provider.GetRequiredService<DetachedRecords>(),
            provider.GetRequiredService<LibraryAccess>(),
            provider.GetRequiredService<FreshUserData>(),
            applicationHost,
            provider.KitClock()));
    }
}
