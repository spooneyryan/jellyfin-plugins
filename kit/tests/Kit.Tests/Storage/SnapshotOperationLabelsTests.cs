using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Storage;

/// <summary>
/// kit.js names every pre-operation snapshot's operation in words (<c>kit.labels.snapshotOperation</c>), so its table
/// must list exactly the operations of <see cref="SnapshotOperations.All"/>: a new operation without words would show
/// as "a change".
/// </summary>
public sealed partial class SnapshotOperationLabelsTests
{
    private static string KitJs => File.ReadAllText(Path.Combine(PluginIdentityChecks.FindRepositoryRoot(), "kit", "web", "kit.js"));

    [Fact]
    public void KitJs_HasWordsForEveryOperation_AndNoOther()
    {
        var labelled = LabelledOperations(KitJs);

        Assert.Equal(SnapshotOperations.All.OrderBy(o => o, StringComparer.Ordinal), labelled.OrderBy(o => o, StringComparer.Ordinal));
    }

    [Fact]
    public void KitJs_SnapshotOperationLabel_ReadsThatTable_AndFallsBackToOther()
    {
        var js = KitJs;

        Assert.Matches(new Regex(@"snapshotOperation:\s*function\s*\(code\)\s*\{[^}]*SNAPSHOT_OPERATIONS\[code\][^}]*SNAPSHOT_OPERATIONS\.other", RegexOptions.Singleline), js);
    }

    [Fact]
    public void LabelledOperations_ReadsQuotedAndBareKeys()
    {
        const string Js = "const SNAPSHOT_OPERATIONS = Object.freeze({\n    restore: 'a restore',\n    'apply-policy': 'x, y: z',\n    other: 'a change'\n});\n";

        Assert.Equal(["restore", "apply-policy", "other"], LabelledOperations(Js));
    }

    private static string[] LabelledOperations(string js)
    {
        var table = TableRegex().Match(js);
        Assert.True(table.Success, "kit.js has no SNAPSHOT_OPERATIONS table");

        return KeyRegex().Matches(table.Groups["body"].Value).Select(m => m.Groups["key"].Value).ToArray();
    }

    [GeneratedRegex(@"const SNAPSHOT_OPERATIONS = Object\.freeze\(\{(?<body>.*?)\}\);", RegexOptions.Singleline)]
    private static partial Regex TableRegex();

    [GeneratedRegex(@"^\s*'?(?<key>[a-z][a-z-]*)'?\s*:", RegexOptions.Multiline)]
    private static partial Regex KeyRegex();
}
