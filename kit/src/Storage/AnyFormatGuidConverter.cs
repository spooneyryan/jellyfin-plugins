using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Kit.Storage;

/// <summary>
/// Reads a GUID in any form .NET writes one (32 digits as Jellyfin's API and web client send ids, hyphenated, with
/// braces or parentheses, in either case) and writes one chosen form. System.Text.Json alone reads only the
/// hyphenated form, so an id written by Jellyfin, by another tool or by hand would fail the whole document.
/// </summary>
/// <remarks>
/// Add it to the <see cref="JsonSerializerOptions.Converters"/> of options that read ids from outside the plugin's own
/// store: <c>new AnyFormatGuidConverter(AnyFormatGuidConverter.Digits)</c> where Jellyfin's form is written,
/// <c>new AnyFormatGuidConverter(AnyFormatGuidConverter.Hyphenated)</c> where the store's is. A <c>Guid?</c> is read
/// through it too. A value that isn't a GUID string is a <see cref="JsonException"/>.
/// </remarks>
internal sealed class AnyFormatGuidConverter : JsonConverter<Guid>
{
    /// <summary>The <c>N</c> format: 32 digits, as Jellyfin writes ids.</summary>
    public const string Digits = "N";

    /// <summary>The <c>D</c> format: hyphenated, as System.Text.Json and the kit's stores write ids.</summary>
    public const string Hyphenated = "D";

    private readonly string _writeFormat;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnyFormatGuidConverter"/> class.
    /// </summary>
    /// <param name="writeFormat">The form written: <see cref="Digits"/> or <see cref="Hyphenated"/>.</param>
    public AnyFormatGuidConverter(string writeFormat)
    {
        if (writeFormat is not (Digits or Hyphenated))
        {
            throw new ArgumentException("The format written is N or D.", nameof(writeFormat));
        }

        _writeFormat = writeFormat;
    }

    /// <inheritdoc />
    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String && Guid.TryParse(reader.GetString(), out var id)
            ? id
            : throw new JsonException("An id must be a GUID string.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString(_writeFormat, CultureInfo.InvariantCulture));
    }
}
