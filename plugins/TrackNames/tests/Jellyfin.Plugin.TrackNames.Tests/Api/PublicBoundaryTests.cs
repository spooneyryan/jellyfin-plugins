using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Kit.Diagnostics;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.TestSupport.Api;
using Jellyfin.Plugin.Kit.Web;
using Jellyfin.Plugin.TrackNames.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Settings;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Api;

/// <summary>
/// The public/internal boundary (the suite's pattern): only controllers, the parts Jellyfin creates, the configuration,
/// the service interfaces the controllers take and DTOs are public; everything else is internal.
/// </summary>
public sealed class PublicBoundaryTests
{
    private static readonly System.Reflection.Assembly Assembly = typeof(Plugin).Assembly;

    [Fact]
    public void Boundary_HasNoProblems()
    {
        var problems = PublicBoundaryChecks.Check(Assembly, TrackNamesKit.Options.SchemaPrefix);

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void PublicSurface_IsThePinnedSet()
    {
        // A new public type fails here until it is added on purpose, with its role.
        var surface = PublicBoundaryChecks.Describe(Assembly, TrackNamesKit.Options.SchemaPrefix, "Jellyfin.Plugin.TrackNames");

        AssertTypes([typeof(TrackNamesAdminController), typeof(TrackNamesCandidatesController), typeof(TrackNamesController), typeof(TrackNamesDiagnosticsController), typeof(TrackNamesHistoryController), typeof(TrackNamesItemsController), typeof(TrackNamesJobsController)], surface.OfRole(PublicRole.Controller));
        AssertTypes([typeof(FindCandidatesTask), typeof(Plugin), typeof(PluginServiceRegistrator), typeof(ReapplyNamesTask), typeof(TrackNamesIgnoreRule)], surface.OfRole(PublicRole.JellyfinPart));
        AssertTypes([typeof(PluginConfiguration)], surface.OfRole(PublicRole.Configuration));
        AssertTypes([typeof(ITrackNamesCandidates), typeof(Jellyfin.Plugin.TrackNames.Jobs.ITrackNamesFileJobs), typeof(ITrackNamesHistory), typeof(ITrackNamesSettings), typeof(ITrackNamesTrackNames)], surface.OfRole(PublicRole.ServiceInterface));
        AssertTypes(
            [
                typeof(TrackNamesCandidateDismissalDto), typeof(TrackNamesCandidateDto), typeof(TrackNamesCandidateReasonDto), typeof(TrackNamesCandidateScanDto),
                typeof(TrackNamesCandidateTrackDto), typeof(TrackNamesCandidatesDto), typeof(TrackNamesCandidatesDismissDto),
                typeof(TrackNamesCandidatesDismissResultDto), typeof(TrackNamesDismissedDto), typeof(TrackNamesDismissedItemDto), typeof(TrackNamesFileJobDto), typeof(TrackNamesFileJobTrackDto), typeof(TrackNamesFileRefusalDto), typeof(TrackNamesFileWriteDto), typeof(TrackNamesHistoryDto), typeof(TrackNamesHistoryEntryDto),
                typeof(TrackNamesItemEligibilityDto), typeof(TrackNamesItemMenuDto), typeof(TrackNamesItemTrackDto), typeof(TrackNamesItemTracksDto), typeof(TrackNamesMkvToolNixDto), typeof(TrackNamesSettingsDto), typeof(TrackNamesSettingsChangeDto),
                typeof(TrackNamesTrackNameDto), typeof(TrackNamesTrackNamesDto)
            ],
            surface.OfRole(PublicRole.Dto));
        AssertTypes([], surface.OfRole(PublicRole.Facade));
        Assert.Empty(surface.Unclassified);
        Assert.Empty(surface.ReachedOutsideModels);

        // The kit's public types are the interfaces the controllers take and the abstract bases of the post-scan and
        // maintenance tasks, compiled in with the whole kit whether or not the plugin has such a task.
        AssertTypes([typeof(IKitDiagnostics), typeof(KitMaintenanceTaskBase), typeof(KitPostScanTaskBase), typeof(IEmbeddedScript), typeof(Kit.Web.Pages.IKitPages)], surface.KitPublicTypes);
    }

    [Fact]
    public void TheConfigurationProvider_TheSettingsService_AndTheKitOptions_AreInternal()
    {
        Type[] internals =
        [
            typeof(IPluginConfigurationProvider), typeof(PluginConfigurationProvider), typeof(SettingsService), typeof(TrackNamesKit), typeof(CandidatesService),
            typeof(CandidateFinder), typeof(CandidateStore), typeof(DismissalStore), typeof(OverrideStore), typeof(OverrideApplier), typeof(TrackNamesService), typeof(MediaStreamRepositoryDecorator), typeof(CandidateLibrary), typeof(Jellyfin.Plugin.TrackNames.Tracks.TrackReader), typeof(Jellyfin.Plugin.TrackNames.Tracks.TrackFingerprint), typeof(DispositionProbe),
            typeof(AuditLog), typeof(HistoryService), typeof(HistoryEntry), typeof(Jellyfin.Plugin.TrackNames.Storage.StoreQueue<HistoryDocument>),
            typeof(Jellyfin.Plugin.TrackNames.Files.FileWriteCheck), typeof(Jellyfin.Plugin.TrackNames.Files.MkvToolNixLocator), typeof(Jellyfin.Plugin.TrackNames.Files.WritePaths), typeof(Jellyfin.Plugin.TrackNames.Files.PlaybackUse),
            typeof(Jellyfin.Plugin.TrackNames.Jobs.FileJobRunner), typeof(Jellyfin.Plugin.TrackNames.Jobs.FileJobsService), typeof(Jellyfin.Plugin.TrackNames.Jobs.FileJobStore), typeof(Jellyfin.Plugin.TrackNames.Jobs.FileJob),
            typeof(Jellyfin.Plugin.TrackNames.Files.Mkv.MkvTools), typeof(Jellyfin.Plugin.TrackNames.Files.Mkv.MkvBackup), typeof(Jellyfin.Plugin.TrackNames.Files.WatcherScopes),
        ];

        Assert.All(internals, type => Assert.False(type.IsVisible, type.FullName));
    }

    private static void AssertTypes(IEnumerable<Type> expected, IEnumerable<Type> actual)
        => Assert.Equal(expected.Select(t => t.FullName).Order(StringComparer.Ordinal), actual.Select(t => t.FullName));
}
