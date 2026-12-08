using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport.Storage;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Tests.History;

/// <summary>The kit's store conformance suite on <c>history.json</c>.</summary>
public sealed class AuditLogConformanceTests : StoreConformanceTests
{
    private protected override StoreConformanceSubject CreateSubject() => new AuditLogConformance();
}

internal sealed class AuditLogConformance : StoreConformance<HistoryDocument>
{
    private static readonly DateTime Changed = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    public override int CurrentVersion => HistoryDocument.CurrentVersion;

    public override string StoreFileName => AuditLog.FileName;

    public override HistoryDocument CreateEmpty() => HistoryDocument.CreateEmpty();

    public override HistoryDocument AddRecord(HistoryDocument document, int number)
    {
        var id = new Guid(number, 0x7a13, 0x4c2e, 0x9a, 0x0f, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66);
        var named = new OverrideTrackRecord
        {
            AudioPosition = 2,
            Fingerprint = new TrackFingerprint(2, 3, "ac3", 2, "eng", 9_300_000, "ENG - DOLBY", 192_000, 48_000, null, "stereo"),
            Name = "Commentary with \"Ridley\" Scott ✂ " + number,
            Kind = number % 2 == 0 ? TrackKinds.Commentary : null,
            ChangedBy = number % 2 == 0 ? null : id,
            ChangedUtc = Changed.AddMinutes(number)
        };
        var entry = new HistoryEntry
        {
            Id = id,
            ChangedUtc = Changed.AddMinutes(number),
            ChangedBy = number % 2 == 0 ? null : id,
            Source = number % 3 == 0 ? HistorySources.System : HistorySources.Manual,
            Kind = number % 3 == 0 ? HistoryKinds.Stale : HistoryKinds.Rename,
            Where = HistoryWhere.Jellyfin,
            ItemId = id,
            ItemName = "Amélie ✂ 日本語 " + number,
            VersionName = "Amélie " + number,
            Path = @"C:\media\Amélie " + number + ".mkv",
            AudioPosition = 2,
            OldName = "ENG - DOLBY",
            NewName = named.Name,
            Detail = number % 3 == 0 ? "Ambiguous: Alike: track 3" : null,
            Fingerprint = named.Fingerprint,
            After = named,
            UndoOf = number % 4 == 0 ? id : null
        };
        return document.Append([entry]);
    }

    public override int CountRecords(HistoryDocument document) => document.Entries.Count;

    public override JsonDocumentStore<HistoryDocument> CreateStore(
        string file,
        int currentVersion,
        Func<HistoryDocument> createEmpty,
        IReadOnlyList<IJsonMigration> migrations,
        ILogger logger,
        TimeProvider timeProvider)
        => currentVersion == CurrentVersion && migrations.Count == 0
            ? AuditLog.CreateStore(file, logger, timeProvider, recoveryPage: true)
            : base.CreateStore(file, currentVersion, createEmpty, migrations, logger, timeProvider);

    public override bool AddUnknownRecordField(JsonObject root, string name, JsonNode value)
    {
        if (root["Entries"] is JsonArray entries && entries.FirstOrDefault() is JsonObject first)
        {
            first[name] = value;
            return true;
        }

        return false;
    }
}
