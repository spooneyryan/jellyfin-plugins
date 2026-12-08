using System;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mkv;

/// <summary>
/// mkvpropedit's arguments: one list item each (never a command line), the track named by its UID, and the flag's
/// changes there and back.
/// </summary>
public sealed class MkvEditTests
{
    [Fact]
    public void TheArguments_NameTracksByUid_OneItemEach_WithQuotesAndSpacesAsTheyAre()
    {
        var name = "Commentary with \"Ridley\" Scott & Co; rm -rf / $(x) — ünïcødé";

        var arguments = MkvEdit.Arguments(@"C:\media\A film\a.mkv", [new MkvEdit("18446744073709551615", name, FlagChange.Set), new MkvEdit("42", null, FlagChange.Remove)]);

        Assert.Equal(
            [
                @"C:\media\A film\a.mkv", "--ui-language", "en", "--gui-mode", "--flush-on-close",
                "--edit", "track:=18446744073709551615", "--set", "name=" + name, "--set", "flag-commentary=1",
                "--edit", "track:=42", "--delete", "name", "--delete", "flag-commentary"
            ],
            arguments);
    }

    [Theory]
    [InlineData("Keep", null)]
    [InlineData("Set", "flag-commentary=1")]
    [InlineData("Clear", "flag-commentary=0")]
    public void TheFlag_IsSetClearedOrLeftAlone(string change, string? expected)
    {
        var flag = Enum.Parse<FlagChange>(change);
        var arguments = MkvEdit.Arguments("a.mkv", [new MkvEdit("7", "Name", flag)]);

        if (expected is null)
        {
            Assert.DoesNotContain(arguments, a => a.Contains("flag", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal(["--set", expected], arguments.Skip(arguments.Count - 2));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a2")]
    [InlineData("-1")]
    [InlineData("1 --delete name")]
    public void AUidThatIsntANumber_IsRefused(string uid)
    {
        Assert.ThrowsAny<ArgumentException>(() => MkvEdit.Arguments("a.mkv", [new MkvEdit(uid, "Name", FlagChange.Keep)]));
    }

    [Theory]
    [InlineData(null, null, "Keep")]
    [InlineData(true, true, "Keep")]
    [InlineData(null, true, "Set")]
    [InlineData(false, true, "Set")]
    [InlineData(true, null, "Remove")]
    [InlineData(true, false, "Clear")]
    public void BetweenAndAfter_GoThereAndBack(bool? before, bool? after, string expected)
    {
        var change = Enum.Parse<FlagChange>(expected);
        Assert.Equal(change, MkvEdit.Between(before, after));
        Assert.Equal(after, MkvEdit.After(before, change));

        // An undo goes from after back to before: the element removed when the file had none.
        Assert.Equal(before, MkvEdit.After(after, MkvEdit.Between(after, before)));
    }
}
