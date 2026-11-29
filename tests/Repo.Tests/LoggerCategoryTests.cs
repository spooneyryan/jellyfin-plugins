using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Xunit;

namespace Jellyfin.Plugins.Repo.Tests;

/// <summary>
/// The logger-category rule (kit README, "Logger categories"): a plugin's own class logs under its own type name
/// (<c>ILogger&lt;T&gt;</c>, or <c>services.PluginLogger&lt;T&gt;()</c> in a registrator), and only kit components log under
/// <c>Jellyfin.Plugin.&lt;Name&gt;.Kit.&lt;Component&gt;</c>. So no plugin source builds a kit category for a component of
/// its own: it may only ask for the kit's <c>Storage</c> and <c>Users</c> loggers, which it hands to kit classes.
/// </summary>
public sealed partial class LoggerCategoryTests
{
    private static readonly string RepositoryRoot = PluginIdentityChecks.FindRepositoryRoot();

    public static TheoryData<string> Plugins => new(PluginIdentityChecks.FindPluginFolders(RepositoryRoot));

    [Theory]
    [MemberData(nameof(Plugins))]
    public void PluginSources_NeverNameAKitLoggerCategoryForTheirOwnComponents(string plugin)
    {
        var offending = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot, "plugins", plugin), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(RepositoryRoot, file);
            var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Contains("tests") || parts.Contains("obj") || parts.Contains("bin"))
            {
                continue;
            }

            offending.AddRange(Find(File.ReadAllText(file)).Select(found => relative + ": " + found));
        }

        Assert.True(
            offending.Count == 0,
            $"plugins/{plugin} builds a kit logger category for a component of its own; use ILogger<T> or services.PluginLogger<T>():{Environment.NewLine}{string.Join(Environment.NewLine, offending)}");
    }

    [Theory]
    [InlineData("XKit.Options.CreateLogger(services.GetRequiredService<ILoggerFactory>(), \"Sync\")", true)]
    [InlineData("var category = XKit.Options.GetLoggerCategory(\"Startup\");", true)]
    [InlineData("services.KitLogger(\"Planner\")", true)]
    [InlineData("services.KitLogger(PlannerComponent)", true)]
    [InlineData("services.KitLogger(KitLogComponents.Storage)", false)]
    [InlineData("services.KitLogger(KitLogComponents.Users)", false)]
    [InlineData("services.PluginLogger<LibrarySync>()", false)]
    [InlineData("loggerFactory.CreateLogger<LibrarySync>()", false)]
    [InlineData("// XKit.Options.CreateLogger(factory, \"Sync\") was the old form", false)]
    public void TheSearch_FindsTheShapesItLooksFor(string source, bool found)
        => Assert.Equal(found, Find(source).Any());

    private static IEnumerable<string> Find(string source)
        => source.Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .SelectMany(line => KitCategory().Matches(line).Select(m => m.Value))
            .ToList();

    // Options.CreateLogger(...) and GetLoggerCategory(...) give a kit category; KitLogger(...) may only name the kit's
    // Storage and Users components.
    [GeneratedRegex(@"Options\.CreateLogger\(|\bGetLoggerCategory\(|\bKitLogger\((?!KitLogComponents\.(Storage|Users)\))[^)]*\)")]
    private static partial Regex KitCategory();
}
