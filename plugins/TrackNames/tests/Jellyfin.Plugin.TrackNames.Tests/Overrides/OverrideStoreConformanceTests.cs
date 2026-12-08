using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport.Storage;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>The kit's store conformance suite on <c>overrides.json</c>.</summary>
public sealed class OverrideStoreConformanceTests : StoreConformanceTests
{
    private protected override StoreConformanceSubject CreateSubject() => new OverrideStoreConformance();
}

internal sealed class OverrideStoreConformance : StoreConformance<OverridesDocument>
{
    private static readonly DateTime Named = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    public override int CurrentVersion => OverridesDocument.CurrentVersion;

    public override string StoreFileName => OverrideStore.FileName;

    public override OverridesDocument CreateEmpty() => OverridesDocument.CreateEmpty();

    public override OverridesDocument AddRecord(OverridesDocument document, int number)
    {
        var id = new Guid(number, 0x7a13, 0x4c2e, 0x9a, 0x0f, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66);
        var record = new OverrideItemRecord
        {
            Name = "Amélie ✂ 日本語 " + number,
            File = new FileIdentity(@"C:\media\Amélie " + number + ".mkv", 31_457_280_000 + number, Named.AddSeconds(number)),
            OrphanedUtc = number % 3 == 0 ? Named : null,
            Tracks =
            [
                new OverrideTrackRecord
                {
                    AudioPosition = 2,
                    Fingerprint = new TrackFingerprint(2, 3, "ac3", 2, "eng", 9_300_000, "ENG - DOLBY", 192_000, 48_000, null, "stereo"),
                    Name = "Commentary with \"Ridley\" Scott ✂ " + number,
                    Kind = number % 2 == 0 ? TrackKinds.Commentary : null,
                    ChangedBy = number % 2 == 0 ? null : id,
                    ChangedUtc = Named.AddMinutes(number),
                    State = number % 4 == 0 ? OverrideState.Stale : OverrideState.Applied,
                    StaleReason = number % 4 == 0 ? StaleReasons.Ambiguous : null,
                    StaleDetail = number % 4 == 0 ? "Alike: track 3" : null,
                    StaleUtc = number % 4 == 0 ? Named : null
                }
            ]
        };
        return document.WithItem(id, record);
    }

    public override int CountRecords(OverridesDocument document) => document.Items.Count;

    public override JsonDocumentStore<OverridesDocument> CreateStore(
        string file,
        int currentVersion,
        Func<OverridesDocument> createEmpty,
        IReadOnlyList<IJsonMigration> migrations,
        ILogger logger,
        TimeProvider timeProvider)
        => currentVersion == CurrentVersion && migrations.Count == 0
            ? OverrideStore.CreateStore(file, logger, timeProvider, recoveryPage: true)
            : base.CreateStore(file, currentVersion, createEmpty, migrations, logger, timeProvider);

    public override bool AddUnknownRecordField(JsonObject root, string name, JsonNode value)
    {
        if (root["Items"] is JsonObject items)
        {
            foreach (var (_, item) in items)
            {
                ((JsonObject)item!)[name] = value;
                return true;
            }
        }

        return false;
    }
}
