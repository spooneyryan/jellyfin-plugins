using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Kit.TestSupport.Api;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Api;

/// <summary>
/// The kit's API checks on Track Names.
/// </summary>
public sealed class ApiConventionTests
{
    /// <summary>
    /// Every schema id Track Names publishes (DTO names start with <c>TrackNames</c>). A new schema-visible type fails
    /// <see cref="SchemaIds_AreThePinnedSet_NoneOfThemForeign"/> until it is added here.
    /// </summary>
    private static readonly string[] SchemaIds =
    [
        "TrackNamesCandidateDismissalDto",
        "TrackNamesCandidateDto",
        "TrackNamesCandidateReasonDto",
        "TrackNamesCandidateScanDto",
        "TrackNamesCandidateTrackDto",
        "TrackNamesCandidatesDismissDto",
        "TrackNamesCandidatesDismissResultDto",
        "TrackNamesCandidatesDto",
        "TrackNamesDismissedDto",
        "TrackNamesDismissedItemDto",
        "TrackNamesFileJobDto",
        "TrackNamesFileJobTrackDto",
        "TrackNamesFileRefusalDto",
        "TrackNamesFileWriteDto",
        "TrackNamesHistoryDto",
        "TrackNamesHistoryEntryDto",
        "TrackNamesItemEligibilityDto",
        "TrackNamesItemMenuDto",
        "TrackNamesItemTrackDto",
        "TrackNamesItemTracksDto",
        "TrackNamesMkvToolNixDto",
        "TrackNamesSettingsChangeDto",
        "TrackNamesSettingsDto",
        "TrackNamesTrackNameDto",
        "TrackNamesTrackNamesDto",
    ];

    [Fact]
    public void KitOptions_AreValid()
    {
        Assert.Empty(TrackNamesKit.Options.Validate());
        Assert.Same(typeof(Plugin).Assembly, TrackNamesKit.Options.PluginAssembly);
        Assert.Equal("TrackNames", TrackNamesKit.Options.RoutePrefix);
        Assert.Equal("jftn", TrackNamesKit.Options.Prefix);
    }

    [Fact]
    public void SchemaIds_CarryTheTrackNamesPrefix_AndAreNotForeign()
    {
        AssertNoProblems(SchemaPrefixChecks.Check(typeof(Plugin).Assembly, TrackNamesKit.Options.SchemaPrefix));
    }

    [Fact]
    public void SchemaIds_AreThePinnedSet_NoneOfThemForeign()
    {
        var assembly = typeof(Plugin).Assembly;
        var reached = SchemaPrefixChecks.FindReachedSchemas(ControllerDiscovery.FindControllers(assembly), assembly);

        Assert.Equal(SchemaIds, reached.Select(schema => schema.SchemaId).Distinct().Order(StringComparer.Ordinal));
        Assert.All(reached, schema => Assert.True(schema.IsOwnType, schema.SchemaId));
        Assert.Empty(SchemaIds.Intersect(SchemaPrefixChecks.ForeignSchemaIds, StringComparer.Ordinal));
    }

    [Fact]
    public void ControllerNames_StartWithTheRoutePrefix_AndAreNotCoreNames()
    {
        AssertNoProblems(ControllerNameChecks.CheckNames(typeof(Plugin).Assembly, TrackNamesKit.Options.RoutePrefix));
    }

    [Fact]
    public void Routes_AreUnderTheRoutePrefix()
    {
        AssertNoProblems(ControllerNameChecks.CheckRoutes(typeof(Plugin).Assembly, TrackNamesKit.Options.RoutePrefix));
    }

    [Fact]
    public void OnlyAdminScript_IsAnonymous()
    {
        AssertNoProblems(AnonymousActionChecks.Check(typeof(Plugin).Assembly));
    }

    [Fact]
    public void Checks_SeeEveryController()
    {
        // Guards the checks above against passing vacuously: the AdminScript and the ClientScript, the admin Diagnostics
        // and Settings, the Candidates list, the web client's health reports, the history, the items' tracks and menu, and
        // the file jobs.
        Assert.Equal(
            [typeof(TrackNames.Api.TrackNamesAdminController), typeof(TrackNames.Api.TrackNamesCandidatesController), typeof(TrackNames.Api.TrackNamesController), typeof(TrackNames.Api.TrackNamesDiagnosticsController), typeof(TrackNames.Api.TrackNamesHistoryController), typeof(TrackNames.Api.TrackNamesItemsController), typeof(TrackNames.Api.TrackNamesJobsController)],
            ControllerDiscovery.FindControllers(typeof(Plugin).Assembly).OrderBy(t => t.Name, StringComparer.Ordinal));
    }

    private static void AssertNoProblems(IReadOnlyList<string> problems)
    {
        if (problems.Count > 0)
        {
            Assert.Fail(string.Join(Environment.NewLine, problems));
        }
    }
}
