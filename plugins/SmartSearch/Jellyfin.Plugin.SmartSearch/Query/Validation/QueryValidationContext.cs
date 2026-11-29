using System.Collections.Generic;
using Jellyfin.Data.Enums;

namespace Jellyfin.Plugin.SmartSearch.Query.Validation;

/// <summary>
/// Who validates and under which settings.
/// </summary>
/// <param name="IsAdmin">Whether the caller is an administrator (decided with <c>CurrentUser.IsElevatedAsync</c>).</param>
/// <param name="EnableRegex">Whether <c>Matches</c> is allowed: <c>false</c> in every production caller, as no setting exists yet (see <c>QueryOperators.Dormant</c>); the tests set it.</param>
/// <param name="AllowedItemKinds">The setting <c>AllowedItemKinds</c>; only the kinds of <see cref="QueryLimits"/> count.</param>
internal sealed record QueryValidationContext(bool IsAdmin, bool EnableRegex, IReadOnlyCollection<BaseItemKind> AllowedItemKinds)
{
    /// <summary>Gets the defaults (a non-administrator, regex off, every kind).</summary>
    public static QueryValidationContext User { get; } = new(false, false, QueryLimits.ItemKinds);

    /// <summary>Gets the defaults for an administrator.</summary>
    public static QueryValidationContext Admin { get; } = new(true, false, QueryLimits.ItemKinds);
}
