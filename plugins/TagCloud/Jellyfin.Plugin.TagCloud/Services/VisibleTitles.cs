namespace Jellyfin.Plugin.TagCloud.Services;

/// <summary>
/// One user's titles over an index snapshot (<see cref="VisibilityMasks.Get"/>).
/// </summary>
/// <param name="Key">What the mask is kept under: the user, their access, the scope and the libraries.</param>
/// <param name="Titles">For each ordinal, whether the user sees that title.</param>
/// <param name="Count">How many they see.</param>
/// <param name="Version">Which read of the mask this is: a mask read again, for a new snapshot or because it was too old,
/// has a new one.</param>
internal readonly record struct VisibleTitles(string Key, bool[] Titles, int Count, long Version);
