using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Lifecycle;

/// <summary>
/// The members' last-seen names (Meta.KnownUsers), for Remap by name and Diagnostics.
/// </summary>
internal sealed partial class RatingsUserDataOwner
{
    /// <inheritdoc />
    public KnownUsers KnownUsers
    {
        get
        {
            try
            {
                return Current().Names;
            }
            catch (PluginException ex)
            {
                _logger.LogDebug(ex, "The ratings' user names can't be read now");
                return _cached?.Names ?? KnownUsers.Empty;
            }
        }
    }

    /// <summary>
    /// Records a member's name in <c>Meta.KnownUsers</c> inside a unit of work that writes the member's rating (names
    /// are refreshed on writes); nothing when the name is known already. Never throws for a stored value it can't read.
    /// </summary>
    /// <param name="writer">The unit of work.</param>
    /// <param name="userId">The member.</param>
    /// <param name="name">The member's name now.</param>
    public static void RecordName(IRatingsWriter writer, Guid userId, string? name)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var names = Parse(writer.GetMeta(KnownUsersKey));
        var next = names.With(userId, name);
        if (!ReferenceEquals(next, names))
        {
            writer.SetMeta(KnownUsersKey, Serialize(next));
        }
    }

    /// <inheritdoc />
    public async Task RefreshKnownUsersAsync(IReadOnlyDictionary<Guid, string> currentNames, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentNames);
        if (_store.IsReadOnly)
        {
            return;
        }

        var current = Current();
        if (current.Names.Refresh(current.Counts.Keys, currentNames).Equals(current.Names))
        {
            return;
        }

        await _store.WriteAsync(
            w =>
            {
                var names = Parse(w.GetMeta(KnownUsersKey));
                var next = names.Refresh(current.Counts.Keys, currentNames);
                if (!next.Equals(names))
                {
                    w.SetMeta(KnownUsersKey, Serialize(next));
                }

                return 0;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static KnownUsers Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return KnownUsers.Empty;
        }

        try
        {
            return JsonSerializer.Deserialize<KnownUsers>(json) ?? KnownUsers.Empty;
        }
        catch (JsonException)
        {
            // A cache of names, never worth failing a write for (the kit's KnownUsers remarks).
            return KnownUsers.Empty;
        }
    }

    private static string Serialize(KnownUsers names) => JsonSerializer.Serialize(names);
}
