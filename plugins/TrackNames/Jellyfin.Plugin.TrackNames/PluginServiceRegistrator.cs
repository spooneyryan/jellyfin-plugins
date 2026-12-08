using System.IO;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Web;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Settings;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TrackNames;

/// <summary>
/// Registers the plugin's services with the server.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // First statement: on a Jellyfin line this build isn't for, register nothing but the status.
        if (!KitAbiGuard.Register(serviceCollection, applicationHost, TrackNamesKit.Options))
        {
            return;
        }

        serviceCollection.AddKit(TrackNamesKit.Options);

        // The Dashboard page's module: the kit builds GET /TrackNames/AdminScript from kit.js, Web/admin/js and
        // Web/admin/css. Also the web client's script, GET /TrackNames/ClientScript from kit.js, Web/js and Web/css (the
        // item menu's "Rename audio tracks…" entry and its dialog), which the kit's middleware, the only startup filter,
        // adds to index.html while EnableWebUi is on.
        serviceCollection.AddEmbeddedScript();
        serviceCollection.AddIndexHtmlInjection();

        // Diagnostics: GET /TrackNames/Admin/Diagnostics, the kit's body with the settings' own entry, and
        // POST /TrackNames/Diagnostics/ClientHealth, the web client's anchor reports.
        serviceCollection.AddKitDiagnostics();
        serviceCollection.AddKitDiagnosticsSource("Settings", static provider => provider.GetRequiredService<SettingsService>().Describe());

        serviceCollection.AddSingleton<IPluginConfigurationProvider, PluginConfigurationProvider>();

        // The settings: the Settings tab's GET and POST /TrackNames/Admin/Settings, the API key write-only.
        serviceCollection.AddSingleton<SettingsService>();
        serviceCollection.AddSingleton<ITrackNamesSettings>(static provider => provider.GetRequiredService<SettingsService>());

        // Names kept in Jellyfin: data/tracknames/overrides.json, and the decorator of Jellyfin's stream repository that
        // puts them back inside every save of a file's streams (or, when it can't wrap the repository, the ItemUpdated
        // fallback). The applier takes the library lazily: Jellyfin builds the library with the stream repository.
        // The audit log: data/tracknames/history.json, every change for History and Undo.
        serviceCollection.AddSingleton(static provider => new AuditLog(
            Path.Combine(provider.GetRequiredService<KitPaths>().Root, AuditLog.FileName),
            provider.KitLogger(KitLogComponents.Storage),
            provider.KitClock()));
        serviceCollection.AddKitDiagnosticsSource("History", static provider => provider.GetRequiredService<AuditLog>().Describe());

        StreamRepositoryDecoration.Register(serviceCollection, StreamRepositoryDecoration.TurnedOffForTesting());
        serviceCollection.AddSingleton(static provider => new OverrideStore(
            Path.Combine(provider.GetRequiredService<KitPaths>().Root, OverrideStore.FileName),
            provider.KitLogger(KitLogComponents.Storage),
            provider.KitClock()));
        serviceCollection.AddSingleton<ItemLocks>();
        serviceCollection.AddSingleton(static provider => new OverrideApplier(
            provider.GetRequiredService<OverrideStore>(),
            provider.GetRequiredService<StreamRows>(),
            provider.GetRequiredService<ItemLocks>(),
            provider.GetRequiredService<DecoratorStatus>(),
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            () => provider.GetService<ILibraryManager>(),
            provider.PluginLogger<OverrideApplier>(),
            provider.GetRequiredService<AuditLog>()));
        // What writing a name into the file could do now, for the tracks' answer (read only): MKVToolNix, the path checks,
        // the free space and the playback sessions.
        serviceCollection.AddSingleton(static provider => new MkvToolNixLocator(
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            new ProbeRunner(),
            provider.PluginLogger<MkvToolNixLocator>()));
        serviceCollection.AddSingleton(static provider => new FileWriteCheck(
            provider.GetRequiredService<MkvToolNixLocator>(),
            () => provider.GetService<ILibraryManager>(),
            () => provider.GetService<ISessionManager>(),
            provider.PluginLogger<FileWriteCheck>()));
        // Writing names into files (Part 2): the jobs in data/tracknames/jobs, run one at a time by one worker that
        // recovers the interrupted ones at startup; mkvmerge, mkvpropedit and Jellyfin's ffprobe; the library watcher kept
        // off a file while it is written; Jellyfin's records updated afterwards (no refresh).
        serviceCollection.AddSingleton(static provider => new FileJobStore(
            Path.Combine(provider.GetRequiredService<KitPaths>().Root, FileJobStore.FolderName),
            provider.KitLogger(KitLogComponents.Storage)));
        serviceCollection.AddSingleton(static provider =>
        {
            var encoder = provider.GetRequiredService<IMediaEncoder>();
            return new MkvTools(new ProbeRunner(), () => encoder.ProbePath);
        });
        serviceCollection.AddSingleton(static provider =>
        {
            var encoder = provider.GetRequiredService<IMediaEncoder>();
            return new Mp4Tools(new ProbeRunner(), () => encoder.EncoderPath, () => encoder.ProbePath);
        });
        serviceCollection.AddSingleton(static provider => new WatcherScopes(() => provider.GetService<ILibraryMonitor>()));
        serviceCollection.AddSingleton<IItemUpdater>(static provider => new ItemUpdater(
            provider.GetRequiredService<StreamRows>(),
            provider.GetRequiredService<ItemLocks>(),
            () => provider.GetService<ILibraryManager>(),
            new ChapterImages(() => provider.GetService<IChapterManager>(), () => provider.GetService<IPathManager>(), provider.PluginLogger<ChapterImages>())));
        serviceCollection.AddSingleton(static provider => new FileWriteRecorder(
            provider.GetRequiredService<OverrideStore>(),
            provider.GetRequiredService<StreamRows>(),
            provider.GetRequiredService<ItemLocks>(),
            provider.GetRequiredService<AuditLog>()));
        serviceCollection.AddSingleton(static provider => new FileJobRunner(
            provider.GetRequiredService<FileJobStore>(),
            provider.GetRequiredService<FileWriteCheck>(),
            provider.GetRequiredService<MkvToolNixLocator>(),
            provider.GetRequiredService<MkvTools>(),
            provider.GetRequiredService<WatcherScopes>(),
            provider.GetRequiredService<IItemUpdater>(),
            provider.GetRequiredService<FileWriteRecorder>(),
            provider.GetRequiredService<OverrideStore>(),
            provider.GetRequiredService<StreamRows>(),
            provider.GetRequiredService<AuditLog>(),
            () => provider.GetService<ILibraryManager>(),
            provider.PluginLogger<FileJobRunner>(),
            provider.KitClock(),
            provider.GetRequiredService<Mp4Tools>()));
        serviceCollection.AddSingleton(static provider => new FileJobsService(
            provider.GetRequiredService<FileJobRunner>(),
            provider.GetRequiredService<FileWriteCheck>(),
            provider.GetRequiredService<MkvToolNixLocator>(),
            provider.GetRequiredService<OverrideStore>(),
            provider.GetRequiredService<StreamRows>(),
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            () => provider.GetService<ILibraryManager>(),
            provider.KitClock()));
        serviceCollection.AddSingleton<ITrackNamesFileJobs>(static provider => provider.GetRequiredService<FileJobsService>());
        serviceCollection.AddKitDiagnosticsSource("Files", static provider => provider.GetRequiredService<FileJobsService>().Describe());
        serviceCollection.AddHostedService(static provider => new FileJobWiring(
            provider.GetRequiredService<IServerApplicationHost>(),
            provider.GetRequiredService<FileJobRunner>(),
            provider.PluginLogger<FileJobWiring>()));

        serviceCollection.AddSingleton(static provider => new TrackNamesService(
            provider.GetRequiredService<OverrideApplier>(),
            () => provider.GetService<ILibraryManager>(),
            provider.GetRequiredService<FileWriteCheck>(),
            provider.GetRequiredService<FileJobsService>()));
        serviceCollection.AddSingleton<ITrackNamesTrackNames>(static provider => provider.GetRequiredService<TrackNamesService>());
        serviceCollection.AddKitDiagnosticsSource("Overrides", static provider => provider.GetRequiredService<TrackNamesService>().Describe());
        serviceCollection.AddHostedService(static provider => new OverrideWiring(
            provider.GetRequiredService<IServerApplicationHost>(),
            provider.GetRequiredService<ILibraryManager>(),
            provider.GetRequiredService<OverrideApplier>(),
            () => provider.GetService<IMediaStreamRepository>(),
            provider.PluginLogger<OverrideWiring>()));

        // Reading tracks: the stored streams, and the file's own titles of tracks that show a kept name.
        serviceCollection.AddSingleton<IFileTitleSource>(static provider => provider.GetRequiredService<OverrideStore>());
        serviceCollection.AddSingleton(static provider => new TrackReader(
            provider.GetRequiredService<IMediaStreamRepository>(),
            provider.GetRequiredService<IFileTitleSource>()));

        // The candidate scan: data/tracknames/candidates.json and dismissed.json, the flag probe (Jellyfin's ffprobe),
        // the scan the "Find unnamed commentary tracks" task runs, its schedule, and the Candidates list for the API.
        serviceCollection.AddSingleton(static provider => new DismissalStore(
            Path.Combine(provider.GetRequiredService<KitPaths>().Root, DismissalStore.FileName),
            provider.KitLogger(KitLogComponents.Storage),
            provider.KitClock()));
        serviceCollection.AddSingleton(static provider => new CandidateStore(
            Path.Combine(provider.GetRequiredService<KitPaths>().Root, CandidateStore.FileName),
            provider.GetRequiredService<DismissalStore>(),
            provider.KitLogger(KitLogComponents.Storage),
            provider.KitClock()));
        serviceCollection.AddSingleton<IDispositionProbe>(static provider =>
        {
            var encoder = provider.GetRequiredService<IMediaEncoder>();
            return new DispositionProbe(() => encoder.ProbePath, new ProbeRunner(), provider.PluginLogger<DispositionProbe>());
        });
        serviceCollection.AddSingleton<ICandidateLibrary>(static provider => new CandidateLibrary(provider.GetRequiredService<ILibraryManager>()));
        serviceCollection.AddSingleton(static provider => new CandidateFinder(
            provider.GetRequiredService<ICandidateLibrary>(),
            provider.GetRequiredService<TrackReader>(),
            provider.GetRequiredService<IDispositionProbe>(),
            provider.GetRequiredService<CandidateStore>(),
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.PluginLogger<CandidateFinder>(),
            provider.KitClock()));
        serviceCollection.AddSingleton(static provider =>
        {
            var finder = provider.GetRequiredService<CandidateFinder>();
            var overrides = provider.GetRequiredService<OverrideStore>();
            return new CandidatesService(
                provider.GetRequiredService<CandidateStore>(),
                () => finder.IsRunning,
                provider.PluginLogger<CandidatesService>(),
                provider.GetRequiredService<AuditLog>(),
                (itemId, audioPosition) => overrides.Find(itemId)?.Track(audioPosition) is { State: OverrideState.Applied });
        });
        serviceCollection.AddSingleton<ITrackNamesCandidates>(static provider => provider.GetRequiredService<CandidatesService>());
        serviceCollection.AddKitDiagnosticsSource("Candidates", static provider => provider.GetRequiredService<CandidatesService>().Describe());
        // History and Undo, for the API.
        serviceCollection.AddSingleton(static provider => new HistoryService(
            provider.GetRequiredService<AuditLog>(),
            provider.GetRequiredService<TrackNamesService>(),
            provider.GetRequiredService<CandidatesService>(),
            provider.PluginLogger<HistoryService>()));
        serviceCollection.AddSingleton<ITrackNamesHistory>(static provider => provider.GetRequiredService<HistoryService>());

        serviceCollection.AddHostedService(static provider => new CandidateScheduleKeeper(
            provider.GetRequiredService<IServerApplicationHost>(),
            provider.GetRequiredService<ITaskManager>(),
            provider.GetRequiredService<IPluginConfigurationProvider>(),
            provider.PluginLogger<CandidateScheduleKeeper>()));
    }
}
