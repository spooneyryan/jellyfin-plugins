using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AccessRoles.Access;
using Xunit;

namespace Jellyfin.Plugin.AccessRoles.Tests.Access;

/// <summary>
/// How a library is matched by its folders (the lifecycle's rename backstop, an import's library found by its folders):
/// on Linux two folders whose names differ only in letter case are two folders, so they don't match. Where letter case
/// doesn't count (Windows, macOS), both matches give exactly what the code they replace gave, which the tests copy.
/// </summary>
public sealed class LibraryPathsTests
{
    // Pairs of folder lists: trailing separators (one, two, mixed), white space, blanks, letter case, roots, order.
    private static readonly string[][][] Pairs =
    [
        [[@"D:\Movies"], [@"D:\Movies"]],
        [[@"D:\Movies\"], [@"D:\Movies"]],
        [[@"D:\Movies\\"], [@"D:\Movies"]],
        [["D:/Movies/"], [@"D:\Movies"]],
        [[@"D:\Movies/\"], [@"D:\Movies"]],
        [[@" D:\Movies "], [@"D:\Movies"]],
        [[@"D:\Movies", " "], [@"D:\Movies"]],
        [[@"D:\Movies", string.Empty], [@"D:\Movies", string.Empty]],
        [[@"D:\Media\Kids"], [@"d:\media\kids"]],
        [[@"C:\"], ["C:"]],
        [[@"C:\"], [@"C:\"]],
        [["/media/Kids/"], ["/media/Kids"]],
        [["/media/Kids", "/media/Films"], ["/media/Films", "/media/Kids"]],
        [["/media/Kids"], ["/media/Kids", "/media/Films"]],
        [[], []],
        [[" "], [" "]]
    ];

    public static TheoryData<int> PairIndexes() => [.. Enumerable.Range(0, Pairs.Length)];

    [Fact]
    public void LetterCase_CountsWhereTheFileSystemTellsItApart()
    {
        Assert.False(LibraryPaths.Same(["/media/Kids"], ["/media/kids"], LibraryPaths.For(ignoreCase: false)));
        Assert.True(LibraryPaths.Same([@"D:\Media\Kids"], [@"d:\media\kids"], LibraryPaths.For(ignoreCase: true)));
        Assert.True(LibraryPaths.Same(["/media/Kids"], ["/media/Kids"], LibraryPaths.For(ignoreCase: false)));
        Assert.False(LibraryPaths.Set(["/media/Kids"], LibraryPaths.For(ignoreCase: false)).SetEquals(["/media/kids"]));
    }

    [Fact]
    public void TheServersComparer_IgnoresCaseOnlyOnWindowsAndMacOS()
    {
        var ignoresCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        Assert.Equal(ignoresCase, LibraryPaths.Comparer.Equals("/media/Kids", "/media/kids"));
    }

    [Theory]
    [MemberData(nameof(PairIndexes))]
    public void WhereLetterCaseDoesntCount_TheLifecyclesMatch_IsTheReplacedCodes(int index)
    {
        var (a, b) = (Pairs[index][0], Pairs[index][1]);

        Assert.Equal(ReleasedSameLocations(a, b), LibraryPaths.Same(a, b, LibraryPaths.For(ignoreCase: true)));
    }

    [Theory]
    [MemberData(nameof(PairIndexes))]
    public void WhereLetterCaseDoesntCount_TheImportsFolders_AreTheReplacedCodes(int index)
    {
        var (a, b) = (Pairs[index][0], Pairs[index][1]);
        var comparer = LibraryPaths.For(ignoreCase: true);

        Assert.Equal(ReleasedFolders(a).SetEquals(ReleasedFolders(b)), LibraryPaths.Set(a, comparer).SetEquals(LibraryPaths.Set(b, comparer)));
        Assert.Equal(ReleasedFolders(a).Order(StringComparer.Ordinal), LibraryPaths.Set(a, comparer).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheLifecycle_ComparesTheFoldersAsListed_AndTheImport_IgnoresSpacesAndTrailingSeparators()
    {
        var ordinal = LibraryPaths.For(ignoreCase: false);
        var separator = Path.DirectorySeparatorChar;

        Assert.False(LibraryPaths.Same(["/media/Kids" + separator], ["/media/Kids"], ordinal));
        Assert.True(LibraryPaths.Set(["/media/Kids" + separator + separator, " /media/Films "], ordinal).SetEquals(["/media/Films", "/media/Kids"]));
        Assert.False(LibraryPaths.Same([], [], ordinal));
        Assert.Empty(LibraryPaths.Set([" ", string.Empty], ordinal));
    }

    // LibraryLifecycle.SameLocations as released.
    private static bool ReleasedSameLocations(IReadOnlyList<string> a, IReadOnlyList<string> b)
        => a.Count > 0 && a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);

    // AccessRolesDataImport.Folders as released.
    private static HashSet<string> ReleasedFolders(IEnumerable<string>? paths) => (paths ?? [])
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
