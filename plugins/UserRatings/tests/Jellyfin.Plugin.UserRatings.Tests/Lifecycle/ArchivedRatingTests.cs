using System;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Xunit;

namespace Jellyfin.Plugin.UserRatings.Tests.Lifecycle;

/// <summary>
/// The times of an archived rating: written as UTC with <c>Z</c>, and read back as UTC, also when a line edited by
/// hand has no zone (never taken as the server's local time, which would shift it by the server's UTC offset).
/// </summary>
public sealed class ArchivedRatingTests
{
    private static readonly Guid Id = Guid.Parse("8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1");
    private static readonly Guid UserId = Guid.Parse("0b6f1c0e-3a52-4c1d-9a1e-6c8b7d2f4e10");
    private static readonly DateTime Created = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Detached = new(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ToArchive_WritesEveryTimeAsUtc_WithItsZ()
    {
        var row = new RatingRecord
        {
            Id = Id,
            UserId = UserId,
            Identity = new IdentitySnapshot { ItemId = Guid.NewGuid(), Kind = "Movie", Name = "Heat" },
            Stars2 = 8,
            CreatedUtc = Created,
            UpdatedUtc = Created,
            ReviewUpdatedUtc = Created,
            DetachedUtc = Detached,
            AttachedUtc = Created
        };

        var record = ArchivedRating.ToArchive(row, userKnown: true).Record;

        foreach (var name in new[] { "CreatedUtc", "UpdatedUtc", "ReviewUpdatedUtc", "DetachedUtc", "AttachedUtc" })
        {
            Assert.EndsWith("Z", (string)record[name]!, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("2026-03-01T12:00:00Z")]
    [InlineData("2026-03-01T12:00:00")]
    [InlineData("2026-03-01T14:00:00+02:00")]
    public void FromArchive_ReadsATime_AsTheUtcTimeItNames_AndOneWithoutAZoneAsUtc(string created)
    {
        var archived = new ArchivedRecord
        {
            Id = Id.ToString("D"),
            UserId = UserId,
            Identity = new IdentitySnapshot { ItemId = Guid.NewGuid(), Kind = "Movie", Name = "Heat" },
            DetachedUtc = Detached,
            Record = JsonNode.Parse($$"""
                {"Id":"{{Id:D}}","UserId":"{{UserId:D}}","Stars2":8,"CreatedUtc":"{{created}}","UpdatedUtc":"{{created}}","DetachedUtc":"2026-03-02T12:00:00"}
                """)!.AsObject()
        };

        var row = ArchivedRating.FromArchive(archived)!;

        Assert.Equal((Created, DateTimeKind.Utc), (row.CreatedUtc, row.CreatedUtc.Kind));
        Assert.Equal((Created, DateTimeKind.Utc), (row.UpdatedUtc, row.UpdatedUtc.Kind));
        Assert.Equal((Detached, DateTimeKind.Utc), (row.DetachedUtc!.Value, row.DetachedUtc.Value.Kind));
    }
}
