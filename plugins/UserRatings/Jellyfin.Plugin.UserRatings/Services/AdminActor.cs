using System;
using System.Globalization;

namespace Jellyfin.Plugin.UserRatings.Services;

/// <summary>
/// How the server log names who did an admin action: the admin's user id in its <c>N</c> form, as the database and the
/// API write it, or "an API key" for a call with an API key (which has no user). Never a name.
/// </summary>
internal static class AdminActor
{
    /// <summary>What the log says for a call with an API key.</summary>
    public const string ApiKey = "an API key";

    /// <summary>
    /// Gets the actor as the log writes it.
    /// </summary>
    /// <param name="adminId">The admin's user id, or null for an API key.</param>
    /// <returns>The id in its <c>N</c> form, or <see cref="ApiKey"/>.</returns>
    public static string Of(Guid? adminId) => adminId is { } id ? id.ToString("N", CultureInfo.InvariantCulture) : ApiKey;
}
