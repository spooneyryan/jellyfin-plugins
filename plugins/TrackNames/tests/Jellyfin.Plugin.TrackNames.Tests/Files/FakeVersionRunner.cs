using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;

namespace Jellyfin.Plugin.TrackNames.Tests.Files;

/// <summary>
/// Answers <c>--version</c> as mkvpropedit would, without running anything, and keeps the calls.
/// </summary>
internal sealed class FakeVersionRunner : IProbeRunner
{
    /// <summary>What mkvpropedit 96.0 says.</summary>
    public const string Answer = "mkvpropedit v96.0 ('It's My Life') 64-bit\n";

    /// <summary>Gets the runs.</summary>
    public List<(string Program, IReadOnlyList<string> Arguments)> Runs { get; } = [];

    /// <summary>Gets or sets the answer.</summary>
    public ProbeRun Next { get; set; } = new(0, Answer, false, null);

    /// <summary>
    /// Puts empty mkvpropedit and mkvmerge program files in a folder, as an install would.
    /// </summary>
    /// <param name="folder">The folder, created when it isn't there.</param>
    /// <param name="mkvmerge">Whether mkvmerge is put there too.</param>
    /// <returns>The folder.</returns>
    public static string Install(string folder, bool mkvmerge = true)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Program("mkvpropedit")), string.Empty);
        if (mkvmerge)
        {
            File.WriteAllText(Path.Combine(folder, Program("mkvmerge")), string.Empty);
        }

        return folder;
    }

    /// <summary>
    /// Gets a program's file name on this system.
    /// </summary>
    /// <param name="name">The program.</param>
    /// <returns>Its file name.</returns>
    public static string Program(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>Gets or sets an answer still to come: while set, a run waits for it.</summary>
    public TaskCompletionSource<ProbeRun>? Hold { get; set; }

    /// <inheritdoc/>
    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        lock (Runs)
        {
            Runs.Add((program, arguments));
        }

        return Hold?.Task ?? Task.FromResult(Next);
    }
}
