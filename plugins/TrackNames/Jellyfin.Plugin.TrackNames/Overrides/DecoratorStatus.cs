using System;
using System.Collections.Generic;
using System.Threading;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// Whether the plugin's decorator of Jellyfin's stream repository is in place (<see cref="StreamRepositoryDecoration"/>),
/// and what it did: for the Diagnostics entry, and for the fallback, which works only when it isn't.
/// </summary>
internal sealed class DecoratorStatus
{
    private readonly string? _reason;
    private int _inUse;
    private long _saves;
    private long _rewritten;
    private long _errors;

    private DecoratorStatus(bool registered, string? reason)
    {
        Registered = registered;
        _reason = reason;
    }

    /// <summary>Gets a value indicating whether the decorator was registered in place of Jellyfin's repository.</summary>
    public bool Registered { get; }

    /// <summary>Gets why it isn't in use, when it isn't: not registered, or registered but never created (another
    /// plugin registered its own repository after Track Names').</summary>
    public string? Reason => _reason ?? (Registered && !InUse
        ? "Another plugin registered Jellyfin's stream repository after Track Names, so Track Names' decorator isn't the one Jellyfin uses."
        : null);

    /// <summary>Gets a value indicating whether Jellyfin created the decorator: it is what every reader and writer of
    /// stream rows gets.</summary>
    public bool InUse => Volatile.Read(ref _inUse) == 1;

    /// <summary>Gets a value indicating whether the decorator puts names back inside Jellyfin's own saves: registered,
    /// and created by Jellyfin, so it is the repository every save goes through (or wraps it). Otherwise the fallback
    /// (<c>ItemUpdated</c>) does, after each save.</summary>
    public bool IsActive => Registered && InUse;

    /// <summary>Gets how many saves of items with kept names (or a moved file's) the decorator saw.</summary>
    public long Saves => Interlocked.Read(ref _saves);

    /// <summary>Gets how many of those saves it wrote names into.</summary>
    public long Rewritten => Interlocked.Read(ref _rewritten);

    /// <summary>Gets how many saves failed inside the plugin and were passed on unchanged.</summary>
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>
    /// Gets the status of a registered decorator.
    /// </summary>
    /// <returns>The status.</returns>
    public static DecoratorStatus Active() => new(true, null);

    /// <summary>
    /// Gets the status when the decorator wasn't registered.
    /// </summary>
    /// <param name="reason">Why.</param>
    /// <returns>The status.</returns>
    public static DecoratorStatus NotRegistered(string reason) => new(false, reason);

    /// <summary>Notes that Jellyfin created the decorator.</summary>
    public void Created() => Interlocked.Exchange(ref _inUse, 1);

    /// <summary>Counts a save of an item with kept names.</summary>
    /// <param name="rewritten">Whether names were written into it.</param>
    public void Saved(bool rewritten)
    {
        Interlocked.Increment(ref _saves);
        if (rewritten)
        {
            Interlocked.Increment(ref _rewritten);
        }
    }

    /// <summary>Counts a save that failed inside the plugin.</summary>
    public void Failed() => Interlocked.Increment(ref _errors);

    /// <summary>
    /// Gets the Diagnostics entry's part.
    /// </summary>
    /// <returns>The values.</returns>
    public IDictionary<string, object?> Describe() => new Dictionary<string, object?>
    {
        ["Active"] = IsActive,
        ["Registered"] = Registered,
        ["InUse"] = InUse,
        ["Reason"] = Reason,
        ["Saves"] = Saves,
        ["Rewritten"] = Rewritten,
        ["Errors"] = Errors
    };
}
