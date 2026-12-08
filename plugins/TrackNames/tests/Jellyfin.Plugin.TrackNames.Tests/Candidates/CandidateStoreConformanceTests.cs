using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport.Storage;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Tracks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>The kit's store conformance suite on <c>candidates.json</c>.</summary>
public sealed class CandidateStoreConformanceTests : StoreConformanceTests
{
    private protected override StoreConformanceSubject CreateSubject() => new CandidateStoreConformance();
}

/// <summary>The kit's store conformance suite on <c>dismissed.json</c>.</summary>
public sealed class DismissalStoreConformanceTests : StoreConformanceTests
{
    private protected override StoreConformanceSubject CreateSubject() => new DismissalStoreConformance();
}

internal sealed class CandidateStoreConformance : StoreConformance<CandidatesDocument>
{
    private static readonly DateTime Found = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    public override int CurrentVersion => CandidatesDocument.CurrentVersion;

    public override string StoreFileName => CandidateStore.FileName;

    public override CandidatesDocument CreateEmpty() => CandidatesDocument.CreateEmpty();

    public override CandidatesDocument AddRecord(CandidatesDocument document, int number)
    {
        var id = new Guid(number, 0x7a11, 0x4c2e, 0x9a, 0x0f, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66);
        var record = new CandidateRecord
        {
            ItemId = id,
            PrimaryItemId = number % 3 == 0 ? Guid.NewGuid() : null,
            Type = number % 2 == 0 ? "Movie" : "Episode",
            Name = "Gladiator 日本語 " + number,
            Year = 2000,
            SeriesName = number % 2 == 0 ? null : "Series",
            SeasonNumber = number % 2 == 0 ? null : 1,
            EpisodeNumber = number % 2 == 0 ? null : number,
            File = new FileIdentity(@"C:\media\Gladiator " + number + ".mkv", 31_457_280_000 + number, Found),
            Container = "mkv",
            DurationMs = 9_300_000,
            AddedUtc = Found.AddMinutes(number),
            FoundUtc = Found,
            Score = 3,
            AudioTracks = 3,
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
                    Score = 3,
                    Kind = number % 2 == 0 ? null : TrackKinds.Commentary,
                    Reasons = [new(CandidateReasons.GenericName, "Its name \"ENG - DOLBY\" has only language, codec or channel words.")]
                }
            ],
            Probe = new ProbeRecord { Outcome = ProbeOutcomes.Ok, Commentary = [2], VisualImpaired = [], File = new FileIdentity(@"C:\media\x.mkv", 1, Found), ProbedUtc = Found }
        };
        var probe = new ProbeRecord { ItemId = id, Outcome = number % 3 == 0 ? ProbeOutcomes.NotLocal : ProbeOutcomes.Ok, Commentary = [2], File = record.File, ProbedUtc = Found, Detail = "Détail ✂ " + number };
        return document with { Candidates = [.. document.Candidates, record], Probes = [.. document.Probes, probe], LastScan = new CandidateScanRecord { StartedUtc = Found, FinishedUtc = Found, Files = number, Candidates = number } };
    }

    public override int CountRecords(CandidatesDocument document) => document.Candidates.Count;

    public override JsonDocumentStore<CandidatesDocument> CreateStore(
        string file,
        int currentVersion,
        Func<CandidatesDocument> createEmpty,
        IReadOnlyList<IJsonMigration> migrations,
        ILogger logger,
        TimeProvider timeProvider)
        => currentVersion == CurrentVersion && migrations.Count == 0
            ? CandidateStore.CreateStore(file, logger, timeProvider, recoveryPage: true)
            : base.CreateStore(file, currentVersion, createEmpty, migrations, logger, timeProvider);

    public override bool AddUnknownRecordField(JsonObject root, string name, JsonNode value)
    {
        if (root["Candidates"] is JsonArray { Count: > 0 } candidates)
        {
            ((JsonObject)candidates[0]!)[name] = value;
            return true;
        }

        return false;
    }
}

internal sealed class DismissalStoreConformance : StoreConformance<DismissalsDocument>
{
    private static readonly DateTime Dismissed = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    public override int CurrentVersion => DismissalsDocument.CurrentVersion;

    public override string StoreFileName => DismissalStore.FileName;

    public override DismissalsDocument CreateEmpty() => DismissalsDocument.CreateEmpty();

    public override DismissalsDocument AddRecord(DismissalsDocument document, int number)
    {
        var id = new Guid(number, 0x7a12, 0x4c2e, 0x9a, 0x0f, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66);
        var record = new DismissalRecord
        {
            ItemId = id,
            Name = "Amélie ✂ 日本語 " + number,
            File = number % 4 == 0 ? null : new FileIdentity(@"C:\media\Amélie " + number + ".mkv", 1_000_000 + number, Dismissed.AddSeconds(number)),
            DismissedUtc = Dismissed.AddMinutes(number),
            DismissedBy = number % 2 == 0 ? null : id
        };
        return document with { Dismissed = [.. document.Dismissed, record] };
    }

    public override int CountRecords(DismissalsDocument document) => document.Dismissed.Count;

    public override JsonDocumentStore<DismissalsDocument> CreateStore(
        string file,
        int currentVersion,
        Func<DismissalsDocument> createEmpty,
        IReadOnlyList<IJsonMigration> migrations,
        ILogger logger,
        TimeProvider timeProvider)
        => currentVersion == CurrentVersion && migrations.Count == 0
            ? DismissalStore.CreateStore(file, logger, timeProvider, recoveryPage: true)
            : base.CreateStore(file, currentVersion, createEmpty, migrations, logger, timeProvider);

    public override bool AddUnknownRecordField(JsonObject root, string name, JsonNode value)
    {
        if (root["Dismissed"] is JsonArray { Count: > 0 } dismissed)
        {
            ((JsonObject)dismissed[0]!)[name] = value;
            return true;
        }

        return false;
    }
}
