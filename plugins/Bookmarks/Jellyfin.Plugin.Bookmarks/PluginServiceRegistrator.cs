using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Bookmarks.Clips;
using Jellyfin.Plugin.Bookmarks.Configuration;
using Jellyfin.Plugin.Bookmarks.Import;
using Jellyfin.Plugin.Bookmarks.Integration;
using Jellyfin.Plugin.Bookmarks.Services;
using Jellyfin.Plugin.Bookmarks.Storage;
using Jellyfin.Plugin.Bookmarks.Storage.Migrations;
using Jellyfin.Plugin.Bookmarks.Tasks;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Interop;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.Kit.Web;
using Jellyfin.Plugin.Kit.Web.Pages;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bookmarks;

/// <summary>
/// Registers the plugin's services with the server.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // First statement: on a Jellyfin line this build isn't for, register nothing but the status.
        if (!KitAbiGuard.Register(serviceCollection, applicationHost, BookmarksKit.Options))
        {
            return;
        }

        serviceCollection.AddKit(BookmarksKit.Options);

        // The web UI: the kit's middleware adds the script tag to index.html on every request, and the kit builds the
        // script it loads from kit.js and Web/js.
        serviceCollection.AddIndexHtmlInjection();
        serviceCollection.AddEmbeddedScript();

        // Page hosting: the shells of GET /Bookmarks/Pages/{key}, and the Plugin Pages registration in
        // Auto/PluginPagesOnly mode, for My Bookmarks and My Clips (BookmarksKit).
        serviceCollection.AddKitPages();

        // Diagnostics: the ClientHealth reports browsers send when a jellyfin-web anchor is
        // missing, and the admin Diagnostics body with the store's status.
        serviceCollection.AddKitDiagnostics();
        serviceCollection.AddKitDiagnosticsSource("Store", services => KitDiagnostics.DescribeStore(services.GetRequiredService<IBookmarkStore>().Documents));

        // Jellyfin Enhanced interop: the reader of JE's settings and files (read-only), the shortcut policy
        // the capabilities' ReservedShortcuts and the settings page's warning come from, and the Diagnostics entry
        // JellyfinEnhanced with the overlap banner, the switch-off checklist and "Use B" (BookmarksKit names the feature and
        // the shortcut setting).
        serviceCollection.AddKitJellyfinEnhanced();
        serviceCollection.AddSingleton<IPluginConfigurationProvider, PluginConfigurationProvider>();
        serviceCollection.AddSingleton<BookmarkPaths>();
        // The bookmark store. A file at schema 1 is upgraded on first use, with the clip folders and user names seeded
        // from the plugin's paths, its settings and the server's users.
        serviceCollection.AddSingleton<IBookmarkStore>(services =>
        {
            var paths = services.GetRequiredService<BookmarkPaths>();
            var logger = services.KitLogger(KitLogComponents.Storage);
            var migration = BookmarkStoreMigration1To2.Create(
                paths,
                services.GetRequiredService<IPluginConfigurationProvider>(),
                () => services.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>(),
                logger);
            return BookmarkStore.Create(paths.StoreFile, BookmarkStore.Migrations(migration), logger);
        });

        // While the store is read-only (a newer Bookmarks' file, or an upgrade that failed), every
        // automatic writer stays idle: the clip worker, the janitor, the identity service, the deleted-user policy and the
        // maintenance's own steps.
        serviceCollection.AddSingleton<BackgroundWriteGate>();

        // Clip files: every delete, move and serve goes through ClipFileOps and its guard, which tells the My Clips list's
        // ClipStateCache (below) about every file it moves into place or deletes. When the clip worker starts, the janitor
        // deletes the stale .partial files of jobs an earlier run didn't finish and retries the files an automatic delete
        // couldn't delete. It also confirms a clip folder (an admin's, or the default folder made again after it
        // was deleted), marking its clips missing on the lifecycle's clock.
        serviceCollection.AddSingleton(services => new ClipFileOps(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<BackgroundWriteGate>(),
            services.GetRequiredService<ClipStateCache>(),
            services.GetRequiredService<BookmarkPaths>(),
            services.GetRequiredService<ILogger<ClipFileOps>>(),
            services.KitClock())
        {
            Artwork = () => services.GetRequiredService<ClipArtwork>()
        });
        serviceCollection.AddSingleton<PartialFileJanitor>();

        // A clip's video's artwork beside its file (GiveClipsVideoArtwork): written when a clip is made
        // or renamed and daily, the orphaned files deleted after a delete and daily. ClipFileOps' hooks resolve it when first
        // used, since it takes ClipFileOps itself.
        serviceCollection.AddSingleton<IClipArtworkSource>(services => new LibraryClipArtworkSource(
            services.GetRequiredService<ILibraryManager>(),
            services.GetRequiredService<MediaBrowser.Controller.Providers.IProviderManager>(),
            services.GetRequiredService<MediaBrowser.Model.IO.IFileSystem>(),
            services.GetRequiredService<ILogger<ClipArtwork>>()));
        // With UseClipFirstFrameAsThumbnail: the clip's first frame as its poster and thumb, taken with
        // Jellyfin's ffmpeg (its encoder path read at every use) through the clip jobs' runner.
        serviceCollection.AddSingleton<IClipFrameExtractor>(services =>
        {
            var encoder = services.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>();
            return new ClipFrameExtractor(() => encoder.EncoderPath, services.GetRequiredService<IFfmpegRunner>());
        });
        serviceCollection.AddSingleton(services => new ClipArtwork(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<ClipFileOps>(),
            services.GetRequiredService<IClipArtworkSource>(),
            services.GetRequiredService<IPluginConfigurationProvider>(),
            services.GetRequiredService<ILogger<ClipArtwork>>(),
            services.GetRequiredService<IClipFrameExtractor>()));

        // The free-space guard: the probe (GetDiskFreeSpaceExW on the nearest existing folder), the checks when a clip is
        // asked for and when it starts, the watchdog, the disk-full wording, and Diagnostics' ClipStorage entry for the
        // current clip folder, with its free-space line and warnings.
        serviceCollection.AddSingleton<IDriveSpaceProbe, DriveSpaceProbe>();
        serviceCollection.AddSingleton<ClipStorageGuard>();
        serviceCollection.AddKitDiagnosticsSource("ClipStorage", services => ClipFolderWarnings(services, services.GetRequiredService<ClipStorageGuard>().DescribeCurrentRoot()));

        // The clip file renames not finished: how many wait, the journal entries that can't be read (an
        // admin looks at those), the clips they hold; the renames' history kept for a restore.
        serviceCollection.AddKitDiagnosticsSource("ClipRenames", services => services.GetRequiredService<ClipFileOps>().DescribeRenames());

        // What this server's ffmpeg can do for the clips: its version, the encoders Accurate clips and exports use, and
        // what it can't make.
        serviceCollection.AddKitDiagnosticsSource("Ffmpeg", services => FfmpegRequirements.Describe(services.GetRequiredService<IMediaEncoder>()));

        serviceCollection.AddSingleton<IFfmpegRunner, FfmpegRunner>();
        // A new clip's name follows the renames' rule of taken names (any record's path, a file waiting to be deleted, a
        // rename's paths, besides a file there and a .partial).
        serviceCollection.AddSingleton<IClipPlanner>(services => new ClipPlanner(
            services.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.IMediaSourceManager>(),
            services.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
            services.GetRequiredService<IPluginConfigurationProvider>(),
            services.GetRequiredService<BookmarkPaths>(),
            services.GetRequiredService<ClipFileOps>()));
        serviceCollection.AddSingleton<ClipExtractionService>();
        serviceCollection.AddSingleton<IClipExtractionService>(services => services.GetRequiredService<ClipExtractionService>());
        serviceCollection.AddHostedService(services => services.GetRequiredService<ClipExtractionService>());

        // Playlist exports: a playlist's videos joined into one MP4 in the clip folder, one at a time,
        // under the clip jobs' rules (the clip worker's folder checks, the free-space guard, the clip file guard). Its worker
        // starts with the first export and stops when the server disposes it.
        serviceCollection.AddSingleton<IPlaylistExportLibrary>(services => new LibraryPlaylistExportLibrary(
            services.GetRequiredService<ILibraryManager>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.IMediaSourceManager>()));
        serviceCollection.AddSingleton(services => new PlaylistExportPlanner(
            services.GetRequiredService<IPlaylistExportLibrary>(),
            services.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
            services.GetRequiredService<IPluginConfigurationProvider>(),
            services.GetRequiredService<BookmarkPaths>(),
            services.GetRequiredService<ClipFileOps>()));
        serviceCollection.AddSingleton<PlaylistExportService>();
        serviceCollection.AddSingleton<IBookmarkPlaylistExport>(services => services.GetRequiredService<PlaylistExportService>());

        serviceCollection.AddSingleton<IBookmarkManager, BookmarkManager>();

        // The My Bookmarks page's lists (filtered and ordered in memory, the library asked only for the page's
        // ItemAvailable, as the caller) and the users' own naming preferences.
        serviceCollection.AddSingleton<IBookmarkQuery, BookmarkQueryService>();
        serviceCollection.AddSingleton<IBookmarkPreferences, BookmarkPreferencesService>();

        // The My Clips page's endpoints: the user's clips, live bookmarks' and those kept when
        // a bookmark was deleted, with what each is right now (the clip files' states kept 30 s, the libraries' folders 60 s),
        // their numbers, the state of the clips being made, and a delete of several, file first. LibraryAccess (the kit's,
        // below) gives the libraries the caller may open, for a library's name.
        serviceCollection.AddSingleton<ClipStateCache>();
        serviceCollection.AddSingleton<ClipLibraryLocations>();

        // The warning that a clip folder is in a Movies or TV library: the settings page's check as the admin
        // types, and Diagnostics' ClipStorage.
        serviceCollection.AddSingleton(services => new ClipFolderInLibrary(
            services.GetRequiredService<ClipLibraryLocations>(),
            services.GetRequiredService<LibraryAccess>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>(),
            services.GetRequiredService<BookmarkPaths>(),
            services.PluginLogger<ClipFolderInLibrary>()));
        serviceCollection.AddSingleton<ClipQueryService>();
        serviceCollection.AddSingleton<IBookmarkClips, ClipService>();

        // The admins' "All users" scope of My Clips: every user's clips, gated by
        // AdminsCanManageAllClips, over the same list, caches and clip file operations.
        serviceCollection.AddSingleton<IBookmarkAdminClips>(services => new AdminClipService(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<ClipQueryService>(),
            services.GetRequiredService<ClipFileOps>(),
            services.GetRequiredService<IClipExtractionService>(),
            services.GetRequiredService<ClipLibraryLocations>(),
            services.GetRequiredService<ILibraryManager>(),
            services.GetRequiredService<LibraryAccess>(),
            services.GetRequiredService<IUserManager>(),
            services.GetRequiredService<IPluginConfigurationProvider>(),
            services.GetRequiredService<ILogger<AdminClipService>>(),
            services.KitClock()));

        // The missing-clip sweep, the daily maintenance's last step (AddBookmarkMaintenanceSteps, below):
        // clip files gone from a clip folder that is there marked missing, the marks of files that are back cleared, clip
        // folders that aren't there left out whole, and after MissingClipRetentionDays a deleted bookmark's kept clip moved
        // into the bookmarks' archive (the identity service owns it) and a bookmark's own clip entry cleared; never a file
        // deleted. Its last run is in Diagnostics' ClipSweep entry.
        serviceCollection.AddSingleton(services => new MissingClipSweep(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<BackgroundWriteGate>(),
            services.GetRequiredService<ClipFileOps>(),
            services.GetRequiredService<IPluginConfigurationProvider>(),
            () => services.GetRequiredService<DetachedRecords>(),
            () => services.GetRequiredService<BookmarkIdentityService>(),
            services.GetRequiredService<ILogger<MissingClipSweep>>(),
            services.KitClock()));
        serviceCollection.AddKitDiagnosticsSource("ClipSweep", services => services.GetRequiredService<MissingClipSweep>().Describe());

        // The clip folders for other plugins: Integration/ClipRootsV1 answers them, with this hosted service as its
        // source after the startup gate, also while the data is read-only; Diagnostics' ClipRoots entry shows what it
        // answers. No plugin in this repository asks it yet.
        serviceCollection.AddHostedService<ClipRootsFacadeService>();
        serviceCollection.AddKitDiagnosticsSource("ClipRoots", _ => ClipRootsFacadeService.Describe());

        // Item identity: the move-journal reader and the resolver, which Bookmarks' identity service (below) uses.
        serviceCollection.AddKitIdentity();
#if KIT_DEMOS
        KitDemoServices.AddIdentityDemo(serviceCollection);
#endif

        // Library changes: the kit's monitor batches Jellyfin's item events for the consumers below, each
        // created on its own (one that can't be created costs only itself, and is tried again every minute), and
        // Library/BookmarksPostScanTask flushes it as a full pass inside every scan (before Jellyfin's own post-scan tasks,
        // whose changes come in the batch right after the scan). The consumer is Bookmarks' identity service (below).
        serviceCollection.AddKitLibraryChanges();
#if KIT_DEMOS
        KitDemoServices.AddLibraryChangeDemo(serviceCollection);
#endif

        // Users and data: the deleted-user policy on Jellyfin's UserDeletedEventArgs (KeepAsOrphan by
        // default: bookmarks without a clip file deleted, those with one kept as tombstones), the reconciler (orphans only,
        // never a deletion), and the Users entry of Diagnostics. The owner is the bookmark store.
        serviceCollection.AddKitUsers();
        serviceCollection.AddSingleton(services => new BookmarkUserDataOwner(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<BackgroundWriteGate>(),
            services.GetRequiredService<ClipFileOps>(),
            () => services.GetRequiredService<IClipExtractionService>(),
            services.PluginLogger<BookmarkUserDataOwner>(),
            services.KitClock(),
            () => services.GetRequiredService<DetachedRecords>(),
            () => services.GetRequiredService<BookmarkIdentityService>()));
        serviceCollection.AddKitUserDataOwner<BookmarkUserDataOwner>();
#if KIT_DEMOS
        KitDemoServices.AddUserDataDemo(serviceCollection, applicationHost);
#endif

        // The record lifecycle and library reads: the verify sweep (at startup after the gate, after library changes with
        // removed folders, daily), the detached records with their archive in data/bookmarks/archive, LibraryAccess and
        // FreshUserData, and the daily maintenance that Tasks/BookmarksMaintenanceTask runs at 03:10: the snapshot of
        // bookmarks.json, the kit's steps (the user reconciliation among them), the clip-file retries and the missing-clip
        // sweep.
        serviceCollection.AddKitLibraryAccess();
        serviceCollection.AddKitVerifier();
        serviceCollection.AddKitDetachedRecords();
        serviceCollection.AddKitMaintenance();
        serviceCollection.AddBookmarkMaintenanceSteps();
#if KIT_DEMOS
        // Before the identity service, so the demo is the first record owner and consumer (see AddLibraryDemo).
        KitDemoServices.AddLibraryDemo(serviceCollection, applicationHost);
#endif

        // Bookmarks' identity service: the identity backfill and the move-journal catch-up after the
        // startup gate (hosted), the library-change consumer (detach, the verify sweep after removed folders, refresh,
        // reattach with the runtime-checked relink policy) and the bookmark store as the kit's record owner; idle while the
        // data is read-only. Library Maintenance reaches it through Integration/ItemMovedHookV1.
        serviceCollection.AddSingleton(services => new BookmarkIdentityService(
            applicationHost,
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<BackgroundWriteGate>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
            services.GetRequiredService<MoveJournalReader>(),
            () => services.GetRequiredService<AttachedRecordVerifier>(),
            () => services.GetRequiredService<DetachedRecords>(),
            services.GetRequiredService<IPluginConfigurationProvider>(),
            services.PluginLogger<BookmarkIdentityService>(),
            services.KitClock()));
        serviceCollection.AddHostedService(services => services.GetRequiredService<BookmarkIdentityService>());
        serviceCollection.AddKitRecordOwner<BookmarkIdentityService>();
        serviceCollection.AddKitLibraryConsumer<BookmarkIdentityService>();
        serviceCollection.AddKitDiagnosticsSource("Identity", services => services.GetRequiredService<BookmarkIdentityService>().Describe());
        serviceCollection.AddSingleton<IBookmarkRecordsAdmin>(services => new BookmarkRecordsAdmin(
            services.GetRequiredService<UserReconciler>(),
            services.GetRequiredService<DetachedRecords>(),
            services.GetRequiredService<BookmarkIdentityService>(),
            services.GetRequiredService<ILogger<BookmarkRecordsAdmin>>()));

        // The Jellyfin Enhanced bookmark import: every user's JE bookmark.json through the kit's
        // reader (read-only), matched as each bookmark's owner through the kit's resolver, a dry run first, then one write of
        // the bookmarks with the ledger; Diagnostics' JeImport entry carries the settings page's gate for the switch-off
        // checklist (an applied import, not a dry run), and the capabilities tell an admin when JE bookmarks wait to be imported.
        serviceCollection.AddSingleton(services => new JellyfinEnhancedBookmarkImporter(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<JellyfinEnhancedReader>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>(),
            services.GetRequiredService<IdentityResolver>(),
            services.GetRequiredService<MoveJournalReader>(),
            services.PluginLogger<JellyfinEnhancedBookmarkImporter>(),
            services.KitClock()));
        serviceCollection.AddSingleton<IBookmarkJeImport>(services => services.GetRequiredService<JellyfinEnhancedBookmarkImporter>());
        serviceCollection.AddKitDiagnosticsSource("JeImport", services => services.GetRequiredService<JellyfinEnhancedBookmarkImporter>().Describe());

        // Each user's bookmarks counted for the admin: counts and sizes, never a bookmark's text, and bookmarks.json's size
        // with a warning above 3 MB.
        serviceCollection.AddKitDiagnosticsSource("BookmarkCounts", services => BookmarkCounts.Describe(
            services.GetRequiredService<IBookmarkStore>(),
            services.GetService<MediaBrowser.Controller.Library.IUserManager>()));

        // The settings page's tools: export and import of the bookmark data with its archive, the snapshots and Restore
        // snapshot, the daily maintenance run now, and the bookmark shortcut's check through the kit's shortcut policy;
        // and an admin's confirmation of a clip folder the missing-clip sweep left out ("This is the clip folder; its
        // clips are gone").
        serviceCollection.AddSingleton<IBookmarkAdminTools>(services => new BookmarkAdminTools(
            services.GetRequiredService<IPluginConfigurationProvider>(),
            services.GetRequiredService<IBookmarkStore>(),
            services.GetRequiredService<UserReconciler>(),
            services.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>(),
            services.GetRequiredService<DetachedRecords>(),
            services.GetRequiredService<BookmarkIdentityService>(),
            () => services.GetService<AttachedRecordVerifier>(),
            services.GetRequiredService<JellyfinEnhancedDiagnostics>(),
            () => services.GetService<MediaBrowser.Model.Tasks.ITaskManager>(),
            applicationHost.SystemId,
            services.PluginLogger<BookmarkAdminTools>(),
            services.KitClock(),
            () => services.GetService<MissingClipSweep>(),
            services.GetRequiredService<ClipFileOps>(),
            () => services.GetService<ClipFolderInLibrary>()));
    }

    // Diagnostics' ClipStorage with the warning that the clip folder is in a Movies or TV library, when the
    // libraries' folders can be read here.
    private static IDictionary<string, object?> ClipFolderWarnings(IServiceProvider services, IDictionary<string, object?> clipStorage)
        => services.GetService<ClipFolderInLibrary>()?.AddTo(clipStorage) ?? clipStorage;
}
