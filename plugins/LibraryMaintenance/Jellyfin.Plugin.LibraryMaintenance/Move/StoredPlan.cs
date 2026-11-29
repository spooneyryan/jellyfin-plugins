using System;
using Jellyfin.Plugin.LibraryMaintenance.Move.Planning;

namespace Jellyfin.Plugin.LibraryMaintenance.Move;

/// <summary>
/// A plan kept for its 15 minutes, for the move job to take by id and hash. Not reached yet: the job isn't built, so
/// nothing reads a stored plan back (<see cref="UserId"/> included) outside the tests.
/// </summary>
/// <param name="PlanId">The plan id.</param>
/// <param name="PlanHash">Its hash.</param>
/// <param name="ExpiresUtc">When it expires.</param>
/// <param name="UserId">The admin who asked for it, or null for an API key.</param>
/// <param name="Unit">The planned unit.</param>
internal sealed record StoredPlan(string PlanId, string PlanHash, DateTime ExpiresUtc, Guid? UserId, MoveUnit Unit);
