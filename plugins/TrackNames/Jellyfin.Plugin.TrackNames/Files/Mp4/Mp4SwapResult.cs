using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// How a run of the MP4 swap's steps ended (<see cref="Mp4Swap.RunAsync"/>).
/// </summary>
/// <param name="Ending">What is under the file's name at the end: the original, the copy, or another file (left
/// alone); null when it got stuck.</param>
/// <param name="Scene">What the three names hold at the end.</param>
/// <param name="Problem">Why it got stuck.</param>
/// <param name="Steps">The steps taken.</param>
/// <param name="NotKept">What of the original's attributes the copy couldn't take, in words.</param>
internal sealed record Mp4SwapResult(Mp4FileState? Ending, Mp4Scene Scene, string? Problem, IReadOnlyList<Mp4Step> Steps, IReadOnlyList<string> NotKept);
