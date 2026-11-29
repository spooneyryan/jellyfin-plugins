using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Storage;

/// <summary>
/// The kit's JSON converters for ids: <see cref="AnyFormatGuidConverter"/> reads a GUID in any form and writes one,
/// and <see cref="UserIdMapJsonConverter{TValue}"/> writes a map keyed by user id as <c>KnownUsers</c> writes its keys.
/// </summary>
public sealed class JsonConvertersTests
{
    private static readonly Guid Id = Guid.Parse("8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1");
    private static readonly Guid Other = Guid.Parse("0b6f1c0e-3a52-4c1d-9a1e-6c8b7d2f4e10");

    [Theory]
    [InlineData("\"8fb8a4d6a3e24d14bd3e1b02f6e7a0c1\"")]
    [InlineData("\"8FB8A4D6A3E24D14BD3E1B02F6E7A0C1\"")]
    [InlineData("\"8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1\"")]
    [InlineData("\"{8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1}\"")]
    [InlineData("\"(8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1)\"")]
    public void AnyFormat_ReadsEveryFormOfAGuid_AlsoAsANullableGuid(string json)
    {
        var options = Options(AnyFormatGuidConverter.Digits);

        Assert.Equal(Id, JsonSerializer.Deserialize<Guid>(json, options));
        Assert.Equal(Id, JsonSerializer.Deserialize<Guid?>(json, options));
        Assert.Equal(Id, JsonSerializer.Deserialize<FxHolder>("{\"Id\":" + json + "}", options)!.Id);
    }

    [Fact]
    public void AnyFormat_WritesTheFormItWasGiven()
    {
        Assert.Equal("\"8fb8a4d6a3e24d14bd3e1b02f6e7a0c1\"", JsonSerializer.Serialize(Id, Options(AnyFormatGuidConverter.Digits)));
        Assert.Equal("\"8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1\"", JsonSerializer.Serialize(Id, Options(AnyFormatGuidConverter.Hyphenated)));
        Assert.Equal("{\"Id\":\"8fb8a4d6a3e24d14bd3e1b02f6e7a0c1\",\"Maybe\":null}", JsonSerializer.Serialize(new FxHolder { Id = Id }, Options(AnyFormatGuidConverter.Digits)));
        Assert.Throws<ArgumentException>(() => new AnyFormatGuidConverter("B"));
    }

    [Theory]
    [InlineData("\"nope\"")]
    [InlineData("\"\"")]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("null")]
    public void AnyFormat_AValueThatIsNoGuidString_IsAJsonException(string json)
    {
        // A number or an object where an id belongs fails as a wrong text does, so a caller's catch (JsonException) holds.
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Guid>(json, Options(AnyFormatGuidConverter.Hyphenated)));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FxHolder>("{\"Id\":" + json + "}", Options(AnyFormatGuidConverter.Hyphenated)));
    }

    [Fact]
    public void AnyFormat_ANullableGuid_ReadsNullAsNull()
        => Assert.Null(JsonSerializer.Deserialize<FxHolder>("{\"Id\":\"8fb8a4d6a3e24d14bd3e1b02f6e7a0c1\",\"Maybe\":null}", Options(AnyFormatGuidConverter.Digits))!.Maybe);

    [Fact]
    public void UserIdMap_WritesItsKeysAsJellyfinWritesIds_InKeyOrder()
    {
        var document = new FxMapDocument { ByUser = new Dictionary<Guid, FxPerUser> { [Id] = new("second"), [Other] = new("first") } };

        var json = JsonSerializer.Serialize(document);

        Assert.Equal("{\"ByUser\":{\"0b6f1c0e3a524c1d9a1e6c8b7d2f4e10\":{\"Text\":\"first\"},\"8fb8a4d6a3e24d14bd3e1b02f6e7a0c1\":{\"Text\":\"second\"}}}", json);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<FxMapDocument>(json)));
    }

    [Fact]
    public void UserIdMap_ReadsKeysInAnyForm_AndDropsWhatIsNoUsersEntry()
    {
        var json = """
            {"ByUser":{
              "8FB8A4D6-A3E2-4D14-BD3E-1B02F6E7A0C1":{"Text":"kept"},
              "{0b6f1c0e-3a52-4c1d-9a1e-6c8b7d2f4e10}":{"Text":"kept too"},
              "not an id":{"Text":"dropped"},
              "00000000000000000000000000000000":{"Text":"dropped"},
              "11111111111141118111111111111111":null}}
            """;

        var read = JsonSerializer.Deserialize<FxMapDocument>(json)!.ByUser;

        Assert.Equal([Other, Id], read.Keys.Order());
        Assert.Equal(("kept", "kept too"), (read[Id].Text, read[Other].Text));
    }

    [Fact]
    public void UserIdMap_ANullMap_ReadsAndWritesAsAnEmptyOne_AndAnythingElseIsAJsonException()
    {
        Assert.Empty(JsonSerializer.Deserialize<FxMapDocument>("{\"ByUser\":null}")!.ByUser);
        Assert.Equal("{\"ByUser\":{}}", JsonSerializer.Serialize(new FxMapDocument { ByUser = null! }));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FxMapDocument>("{\"ByUser\":[]}"));
    }

    private static JsonSerializerOptions Options(string writeFormat) => new() { Converters = { new AnyFormatGuidConverter(writeFormat) } };

    /// <summary>A record with ids.</summary>
    internal sealed class FxHolder
    {
        public Guid Id { get; set; }

        public Guid? Maybe { get; set; }
    }

    /// <summary>A document with a per-user map.</summary>
    internal sealed class FxMapDocument
    {
        [JsonConverter(typeof(UserIdMapJsonConverter<FxPerUser>))]
        public IReadOnlyDictionary<Guid, FxPerUser> ByUser { get; set; } = new Dictionary<Guid, FxPerUser>();
    }

    /// <summary>One user's entry.</summary>
    internal sealed record FxPerUser(string Text);
}
