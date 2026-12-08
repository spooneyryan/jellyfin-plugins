using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Tests.Jobs;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mp4;

/// <summary>
/// The swap of the checked copy and the original, and its recovery, over every state the three names can be left in
/// (by a stop between two steps, or inside the Linux fallback's two renames): the wanted file ends under the name byte
/// for byte whenever it is anywhere, the original or the copy is never the one deleted while it is the only one left, a
/// file that is neither is never touched, and tidying leaves no <c>.tntmp</c> or <c>.tnbak</c>.
/// </summary>
public sealed class Mp4SwapTests : IDisposable
{
    private static readonly Mp4FileState[] States = [Mp4FileState.Missing, Mp4FileState.Original, Mp4FileState.Copy, Mp4FileState.Other];
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, string, string, bool> EveryScene()
    {
        var data = new TheoryData<string, string, string, string, bool>();
        foreach (var name in States)
        {
            foreach (var backup in States)
            {
                foreach (var temp in States)
                {
                    foreach (var want in new[] { Mp4FileState.Original, Mp4FileState.Copy })
                    {
                        foreach (var tidy in new[] { false, true })
                        {
                            data.Add(name.ToString(), backup.ToString(), temp.ToString(), want.ToString(), tidy);
                        }
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [InlineData("Original", "Missing", "Copy", "Copy", "Swap")]
    [InlineData("Original", "Original", "Copy", "Copy", "DeleteBackup")]
    [InlineData("Copy", "Original", "Missing", "Original", "BackupOverName")]
    [InlineData("Copy", "Missing", "Original", "Original", "DeleteName")]
    [InlineData("Copy", "Original", "Missing", "Copy", "DeleteBackup")]
    [InlineData("Missing", "Original", "Copy", "Original", "BackupToName")]
    [InlineData("Missing", "Original", "Copy", "Copy", "TempToName")]
    [InlineData("Missing", "Original", "Missing", "Copy", "BackupToName")]
    [InlineData("Missing", "Missing", "Copy", "Original", "TempToName")]
    [InlineData("Original", "Missing", "Copy", "Original", "DeleteTemp")]
    public void TheNextStep_OfTheMainScenes(string name, string backup, string temp, string want, string step)
        => Assert.Equal(Enum.Parse<Mp4Step>(step), Mp4Swap.Next(new Mp4Scene(S(name), S(backup), S(temp)), S(want), tidy: true).Step);

    [Theory]
    [InlineData("Other", "Original", "Copy")]
    [InlineData("Original", "Other", "Copy")]
    [InlineData("Missing", "Other", "Other")]
    public void AnotherFile_InTheWay_StopsTheSwap_WithWhy(string name, string backup, string temp)
    {
        var (step, ending, stuck) = Mp4Swap.Next(new Mp4Scene(S(name), S(backup), S(temp)), Mp4FileState.Copy, tidy: true);

        Assert.Equal((null, null), (step, ending));
        Assert.False(string.IsNullOrEmpty(stuck));
    }

    // Every scene, both wants, tidy or not: the steps, run on the model, keep the rules and end.
    [Theory]
    [MemberData(nameof(EveryScene))]
    public void EveryScene_EndsWell_OnTheModel(string nameText, string backupText, string tempText, string wantText, bool tidy)
    {
        var want = S(wantText);
        var scene = new Mp4Scene(S(nameText), S(backupText), S(tempText));
        var start = scene;
        for (var i = 0; i < 12; i++)
        {
            var (step, ending, stuck) = Mp4Swap.Next(scene, want, tidy);
            if (step is not { } next)
            {
                AssertEnd(start, scene, ending, stuck, want, tidy);
                return;
            }

            var after = Apply(scene, next);
            AssertSafe(scene, after, next, want);
            scene = after;
        }

        Assert.Fail("No end after 12 steps from " + start);
    }

    // The same on the disk: the three names made with an original, a copy and another file, then the swap run.
    [Theory]
    [MemberData(nameof(EveryScene))]
    public async Task EveryScene_EndsWell_OnTheDisk(string nameText, string backupText, string tempText, string wantText, bool tidy)
    {
        var (name, backup, temp, want) = (S(nameText), S(backupText), S(tempText), S(wantText));
        var (swap, hashes) = Make(name, backup, temp);

        var result = await swap.RunAsync(want, tidy, Ct);

        var start = new Mp4Scene(name, backup, temp);
        var end = swap.Look();
        Assert.Equal(end, result.Scene);
        AssertEnd(start, end, result.Ending, result.Problem, want, tidy);
        foreach (var path in new[] { swap.Path, swap.BackupPath, swap.TempPath }.Where(File.Exists))
        {
            Assert.Contains(Sha(path), hashes.Values);
        }

        // A file that was neither is where it was, as it was.
        foreach (var (path, state) in new[] { (swap.Path, name), (swap.BackupPath, backup), (swap.TempPath, temp) })
        {
            if (state == Mp4FileState.Other)
            {
                Assert.Equal(hashes[Mp4FileState.Other], Sha(path));
            }
        }
    }

    [Fact]
    public async Task TheSwap_ThenTidying_LeavesTheCopy_UnderTheName_WithTheOriginalsAttributes()
    {
        var (swap, hashes) = Make(Mp4FileState.Original, Mp4FileState.Missing, Mp4FileState.Copy);
        var created = new DateTime(2020, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        if (OperatingSystem.IsWindows())
        {
            File.SetCreationTimeUtc(swap.Path, created);
            File.SetAttributes(swap.Path, FileAttributes.Archive | FileAttributes.NotContentIndexed);
        }
        else
        {
            File.SetUnixFileMode(swap.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        swap.Attributes = Mp4Attributes.Of(swap.Path);
        var steps = new List<Mp4Step>();
        swap.BeforeStep = (step, _) => steps.Add(step);

        var swapped = await swap.RunAsync(Mp4FileState.Copy, tidy: false, Ct);
        Assert.Equal((Mp4FileState.Copy, new Mp4Scene(Mp4FileState.Copy, Mp4FileState.Original, Mp4FileState.Missing)), (swapped.Ending, swapped.Scene));
        var tidied = await swap.RunAsync(Mp4FileState.Copy, tidy: true, Ct);

        Assert.Equal([Mp4Step.Swap, Mp4Step.DeleteBackup], steps);
        Assert.Equal(new Mp4Scene(Mp4FileState.Copy, Mp4FileState.Missing, Mp4FileState.Missing), tidied.Scene);
        Assert.Equal(hashes[Mp4FileState.Copy], Sha(swap.Path));
        Assert.Empty(swapped.NotKept);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(created, File.GetCreationTimeUtc(swap.Path));
            Assert.True(File.GetAttributes(swap.Path).HasFlag(FileAttributes.NotContentIndexed));
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(swap.Path));
        }
    }

    [Fact]
    public async Task AStepThatKeepsFailing_IsTriedThreeTimes_ThenSaysWhy_WithTheFilesAsTheyWere()
    {
        var (swap, hashes) = Make(Mp4FileState.Original, Mp4FileState.Missing, Mp4FileState.Copy);
        var tries = 0;
        swap.RetryDelay = TimeSpan.FromMilliseconds(5);
        swap.Operation = (_, _) =>
        {
            tries++;
            throw new IOException("The process cannot access the file because it is being used by another process.");
        };

        var result = await swap.RunAsync(Mp4FileState.Copy, tidy: false, Ct);

        Assert.Equal((null, Mp4Swap.Tries), (result.Ending, tries));
        Assert.Contains("swapping the copy in failed: The process cannot access the file", result.Problem, StringComparison.Ordinal);
        Assert.Equal(new Mp4Scene(Mp4FileState.Original, Mp4FileState.Missing, Mp4FileState.Copy), result.Scene);
        Assert.Equal(hashes[Mp4FileState.Original], Sha(swap.Path));
    }

    [Fact]
    public async Task AStepThatFailsOnce_IsTriedAgain()
    {
        var (swap, hashes) = Make(Mp4FileState.Original, Mp4FileState.Missing, Mp4FileState.Copy);
        var failed = false;
        swap.RetryDelay = TimeSpan.FromMilliseconds(5);
        swap.BeforeStep = (_, _) =>
        {
            if (!failed)
            {
                failed = true;
                swap.Operation = (_, _) =>
                {
                    swap.Operation = null;
                    throw new UnauthorizedAccessException("Access is denied.");
                };
            }
        };

        var result = await swap.RunAsync(Mp4FileState.Copy, tidy: true, Ct);

        Assert.Equal(Mp4FileState.Copy, result.Ending);
        Assert.Equal(hashes[Mp4FileState.Copy], Sha(swap.Path));
        Assert.False(File.Exists(swap.BackupPath) || File.Exists(swap.TempPath));
    }

    // ReplaceFile's error 1177: the original moved to the backup's name, the copy not moved to the name. The names are
    // read again before anything is tried again, and the next step is the one for them (the copy to the name), never
    // the swap tried again on names it wasn't planned for.
    [Fact]
    public async Task AStepThatFailsPartWay_IsNotTriedAgain_TheNextStepIsWorkedOutFromTheNames()
    {
        var (swap, hashes) = Make(Mp4FileState.Original, Mp4FileState.Missing, Mp4FileState.Copy);
        var tried = new List<Mp4Step>();
        swap.RetryDelay = TimeSpan.FromMilliseconds(5);
        swap.Operation = (step, s) =>
        {
            tried.Add(step);
            if (step == Mp4Step.Swap)
            {
                File.Move(s.Path, s.BackupPath);
                throw new IOException("Unable to move the replacement file to the file to be replaced. (1177)");
            }

            s.Operation = null;
            File.Move(s.TempPath, s.Path);
        };

        var result = await swap.RunAsync(Mp4FileState.Copy, tidy: false, Ct);

        Assert.Equal([Mp4Step.Swap, Mp4Step.TempToName], tried);
        Assert.Equal(Mp4FileState.Copy, result.Ending);
        Assert.Equal(hashes[Mp4FileState.Copy], Sha(swap.Path));
        Assert.Equal(hashes[Mp4FileState.Original], Sha(swap.BackupPath));
    }

    [Fact]
    public void AFileOfAnotherSize_OrUnreadable_IsAnother()
    {
        var (swap, _) = Make(Mp4FileState.Other, Mp4FileState.Missing, Mp4FileState.Missing);
        Assert.Equal(Mp4FileState.Other, swap.Identify(swap.Path));
        File.WriteAllBytes(swap.Path, new byte[10]);
        Assert.Equal(Mp4FileState.Other, swap.Identify(swap.Path));
        Directory.CreateDirectory(swap.TempPath);
        Assert.Equal(Mp4FileState.Other, swap.Identify(swap.TempPath));
        Assert.Equal(Mp4FileState.Missing, swap.Identify(swap.BackupPath));
    }

    // The model's effect of a step.
    private static Mp4Scene Apply(Mp4Scene s, Mp4Step step) => step switch
    {
        Mp4Step.Swap => s.Name == Mp4FileState.Original && s.Temp == Mp4FileState.Copy && s.Backup == Mp4FileState.Missing
            ? new Mp4Scene(Mp4FileState.Copy, Mp4FileState.Original, Mp4FileState.Missing)
            : throw new InvalidOperationException("A swap from " + s),
        Mp4Step.TempToName => s.Name == Mp4FileState.Missing ? new Mp4Scene(s.Temp, s.Backup, Mp4FileState.Missing) : throw new InvalidOperationException("TempToName onto a name in use: " + s),
        Mp4Step.BackupToName => s.Name == Mp4FileState.Missing ? new Mp4Scene(s.Backup, Mp4FileState.Missing, s.Temp) : throw new InvalidOperationException("BackupToName onto a name in use: " + s),
        Mp4Step.BackupOverName => s.Backup == Mp4FileState.Original ? new Mp4Scene(s.Backup, Mp4FileState.Missing, s.Temp) : throw new InvalidOperationException("BackupOverName from " + s),
        Mp4Step.DeleteName => s with { Name = Mp4FileState.Missing },
        Mp4Step.DeleteTemp => s with { Temp = Mp4FileState.Missing },
        _ => s with { Backup = Mp4FileState.Missing }
    };

    // A step never moves or deletes another file, and never deletes the last of the original or the copy, unless the
    // copy is wanted, is under the name, and it is the original's second name being let go after the swap.
    private static void AssertSafe(Mp4Scene before, Mp4Scene after, Mp4Step step, Mp4FileState want)
    {
        var touched = step switch
        {
            Mp4Step.DeleteName or Mp4Step.BackupOverName => before.Name,
            Mp4Step.DeleteTemp or Mp4Step.TempToName => before.Temp,
            Mp4Step.DeleteBackup or Mp4Step.BackupToName => before.Backup,
            _ => Mp4FileState.Original
        };
        Assert.NotEqual(Mp4FileState.Other, touched);
        Assert.NotEqual(Mp4FileState.Missing, touched);
        if (step is Mp4Step.DeleteName or Mp4Step.DeleteTemp or Mp4Step.DeleteBackup or Mp4Step.BackupOverName && Count(after, touched) == 0)
        {
            // The last of a file goes only when it is the unwanted one and the wanted one is safe.
            Assert.NotEqual(want, touched);
            Assert.True(Count(after, want) > 0, step + " from " + before + " deleted the last " + touched + " without the " + want);
        }
    }

    private static void AssertEnd(Mp4Scene start, Mp4Scene end, Mp4FileState? ending, string? stuck, Mp4FileState want, bool tidy)
    {
        var mine = new[] { Mp4FileState.Original, Mp4FileState.Copy };
        var wantedThere = Count(start, want) > 0;
        var otherInTheWay = start.Name == Mp4FileState.Other;

        // The wanted file is under the name whenever it was anywhere and the name wasn't taken by another file; but the
        // copy is swapped in for the original only from .tntmp, with .tnbak free of another file.
        var swapBlocked = want == Mp4FileState.Copy && start.Name == Mp4FileState.Original && (start.Temp != Mp4FileState.Copy || start.Backup == Mp4FileState.Other);
        if (wantedThere && !otherInTheWay && !swapBlocked)
        {
            Assert.True(ending == want, "From " + start + " wanting " + want + ": ended " + end + " (" + stuck + ")");
        }

        // Nothing of ours is lost: when the start had the original or the copy, the end has one.
        if (mine.Any(m => Count(start, m) > 0))
        {
            Assert.True(mine.Any(m => Count(end, m) > 0), "From " + start + ": lost everything, ended " + end);
        }

        // Tidied: once the wanted file is under the name, no other name of ours is left.
        if (tidy && ending == want)
        {
            Assert.DoesNotContain(end.Backup, mine);
            Assert.DoesNotContain(end.Temp, mine);
        }

        Assert.True(ending is not null || stuck is not null, "No ending and no reason from " + start);
    }

    private static Mp4FileState S(string state) => Enum.Parse<Mp4FileState>(state);

    private static int Count(Mp4Scene s, Mp4FileState state) => new[] { s.Name, s.Backup, s.Temp }.Count(x => x == state);

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // The three names in a new folder: the original (Gladiator's model), the copy (the second track renamed), another
    // file (an MP4 of the same size, other bytes), as asked.
    private (Mp4Swap Swap, Dictionary<Mp4FileState, string> Hashes) Make(Mp4FileState name, Mp4FileState backup, Mp4FileState temp)
    {
        var folder = _temp.Combine(Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "Gladiator (2000).mp4");
        var sources = Path.Combine(folder, "sources");
        Directory.CreateDirectory(sources);
        var original = Path.Combine(sources, "original");
        var copy = Path.Combine(sources, "copy");
        var other = Path.Combine(sources, "other");
        var model = SyntheticMp4.Gladiator();
        SyntheticMp4.Write(original, model);
        model["streams"]![2]!["tags"]!["title"] = "Commentary";
        SyntheticMp4.Write(copy, model, fastStart: true);
        model["streams"]![2]!["tags"]!["title"] = "Somebody else";
        SyntheticMp4.Write(other, model);
        var files = new Dictionary<Mp4FileState, string> { [Mp4FileState.Original] = original, [Mp4FileState.Copy] = copy, [Mp4FileState.Other] = other };
        foreach (var (target, state) in new[] { (path, name), (Mp4Swap.BackupOf(path), backup), (Mp4Swap.TempOf(path), temp) })
        {
            if (state != Mp4FileState.Missing)
            {
                File.Copy(files[state], target);
            }
        }

        var swap = new Mp4Swap(path, Mp4Layout.Fingerprint(original)!, Mp4Layout.Fingerprint(copy), new FileInfo(original).Length, new FileInfo(copy).Length)
        {
            RetryDelay = TimeSpan.FromMilliseconds(5)
        };
        return (swap, files.ToDictionary(f => f.Key, f => Sha(f.Value)));
    }
}
