namespace Jellyfin.Plugin.Kit.Hosting;

/// <summary>
/// The kit's logger components that have no class of their own to name them: each logs as
/// <c>Jellyfin.Plugin.&lt;Name&gt;.Kit.&lt;Component&gt;</c> (<see cref="KitServiceProviderExtensions.KitLogger"/>).
/// </summary>
/// <remarks>
/// The other kit components are named by their class's <c>LoggerComponent</c>: <c>AbiGuard</c>, <c>Api</c>,
/// <c>ClientHealth</c>, <c>Detached</c>, <c>Diagnostics</c>, <c>LibraryChanges</c>, <c>Maintenance</c>, <c>Pages</c>,
/// <c>Startup</c>, <c>Verifier</c>, <c>WebInjection</c> and <c>WebScript</c>.
/// </remarks>
internal static class KitLogComponents
{
    /// <summary>The stores: <c>JsonDocumentStore</c>, the SQLite database, their snapshots, imports and maintenance steps.</summary>
    public const string Storage = "Storage";

    /// <summary>The users' lifecycle: the reconciler, the marks of deleted users, the user-data owners.</summary>
    public const string Users = "Users";

    /// <summary>The reader of Library Maintenance's move journal.</summary>
    public const string MoveJournal = "MoveJournal";

    /// <summary>The reads and writes of Jellyfin's own user data (<c>FreshUserData</c>).</summary>
    public const string UserData = "UserData";

    /// <summary>The reader of Jellyfin Enhanced's settings and files.</summary>
    public const string JellyfinEnhanced = "JellyfinEnhanced";
}
