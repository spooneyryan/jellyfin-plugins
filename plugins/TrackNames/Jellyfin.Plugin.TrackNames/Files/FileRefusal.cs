namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Why a name can't be written into a file now: a stable code (<see cref="FileRefusals"/>, or a writer's own) and a
/// sentence for the user.
/// </summary>
/// <param name="Code">The code.</param>
/// <param name="Text">The sentence.</param>
internal sealed record FileRefusal(string Code, string Text);
