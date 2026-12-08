using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files;

/// <summary>
/// Finding MKVToolNix: the folder set in Settings, and only it; else the PATH's local folders in order, then the default
/// folder; both programs needed; the version from <c>--version</c>, run once per program file; what it says when it
/// isn't there or doesn't answer.
/// </summary>
public sealed class MkvToolNixLocatorTests : IDisposable
{
    private const string Answer = FakeVersionRunner.Answer;
    private readonly TempDirectory _temp = new();
    private readonly PluginConfiguration _settings = new();
    private readonly FakeVersionRunner _runner = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheSettingsFolder_IsUsed_AndOnlyIt()
    {
        var set = Install("set");
        var installed = Install("installed");
        _settings.MkvToolNixFolder = set;

        var found = await NewLocator(installed).FindAsync(Ct);

        Assert.Equal((true, set, MkvToolNixInfo.FromSetting, "96.0"), (found.Found, found.Folder, found.FoundIn, found.Version));
        Assert.Equal(Path.Combine(set, Program("mkvpropedit")), Assert.Single(_runner.Runs).Program);
        Assert.Equal(["--version"], _runner.Runs[0].Arguments);

        _settings.MkvToolNixFolder = _temp.Combine("empty");
        var missing = await NewLocator(installed).FindAsync(Ct);
        Assert.False(missing.Found);
        Assert.Contains("folder set in Settings", missing.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutASetting_TheInstallFolders_AreLookedInInOrder()
    {
        var first = Install("first");

        var found = await NewLocator(_temp.Combine("nothing"), first, Install("second")).FindAsync(Ct);

        Assert.Equal((true, first, MkvToolNixInfo.FromDefault), (found.Found, found.Folder, found.FoundIn));
    }

    [Fact]
    public void TheInstallFolders_AreProgramFiles_OnWindows_AndUsrBin_Elsewhere_NeverThePath()
    {
        var folders = MkvToolNixLocator.DefaultFolders();
        if (OperatingSystem.IsWindows())
        {
            var expected = new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") }
                .Where(r => !string.IsNullOrEmpty(r))
                .Select(r => Path.Combine(r!, "MKVToolNix"))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            Assert.Equal(expected, folders);
        }
        else
        {
            Assert.Equal(["/usr/bin", "/usr/local/bin"], folders);
        }
    }

    [Fact]
    public async Task NothingFound_SaysToInstallIt_AndOneProgramAlone_IsNotEnough()
    {
        var none = await NewLocator(_temp.Combine("nothing")).FindAsync(Ct);
        Assert.Equal((false, (string?)null), (none.Found, none.Folder));
        Assert.Equal("MKVToolNix wasn't found. Install MKVToolNix or set its folder in Settings.", none.Problem);

        var half = FakeVersionRunner.Install(_temp.Combine("half"), mkvmerge: false);
        var partial = await NewLocator(half).FindAsync(Ct);
        Assert.False(partial.Found);
        Assert.Contains("mkvpropedit but not mkvmerge", partial.Problem, StringComparison.Ordinal);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public async Task AVersionStillComing_IsBeingChecked_AndTheNextLookFindsIt()
    {
        _settings.MkvToolNixFolder = Install("tools");
        _runner.Hold = new TaskCompletionSource<ProbeRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locator = NewLocator([], TimeSpan.FromMilliseconds(50));

        var checking = await locator.FindAsync(Ct);
        Assert.Equal((false, true, (string?)null), (checking.Found, checking.Checking, checking.Version));
        Assert.Contains("being checked", checking.Problem, StringComparison.Ordinal);

        _runner.Hold.SetResult(new ProbeRun(0, Answer, false, null));
        var found = await locator.FindAsync(Ct);
        Assert.Equal((true, false, "96.0"), (found.Found, found.Checking, found.Version));
        Assert.Single(_runner.Runs);
    }

    [Fact]
    public async Task TheVersion_IsAskedOncePerProgramFile()
    {
        var folder = Install("tools");
        _settings.MkvToolNixFolder = folder;
        var locator = NewLocator();

        await locator.FindAsync(Ct);
        await locator.FindAsync(Ct);
        Assert.Single(_runner.Runs);

        Replace(Path.Combine(folder, Program("mkvpropedit")));
        await locator.FindAsync(Ct);
        Assert.Equal(2, _runner.Runs.Count);
    }

    [Theory]
    [InlineData(2, Answer, false, "with a version")]
    [InlineData(0, "something else", false, "with a version")]
    [InlineData(-1, "", true, "in time")]
    public async Task AProgramThatDoesntAnswer_IsNotFound_AndSaysWhy(int exitCode, string output, bool timedOut, string says)
    {
        _settings.MkvToolNixFolder = Install("tools");
        _runner.Next = new ProbeRun(exitCode, output, timedOut, null);

        var found = await NewLocator().FindAsync(Ct);

        Assert.False(found.Found);
        Assert.Contains(says, found.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Answer, "96.0")]
    [InlineData("mkvpropedit v9.4.2 ('Knurl') 32-bit", "9.4.2")]
    [InlineData("  mkvpropedit v100.0", "100.0")]
    [InlineData("mkvmerge v96.0", null)]
    [InlineData("", null)]
    public void ParseVersion_ReadsMkvpropeditsFirstLine(string output, string? version)
    {
        Assert.Equal(version, MkvToolNixLocator.ParseVersion(output));
    }

    public void Dispose() => _temp.Dispose();

    private static string Program(string name) => FakeVersionRunner.Program(name);

    private static void Replace(string program) => File.WriteAllText(program, "a newer one");

    private string Install(string name) => FakeVersionRunner.Install(_temp.Combine(name));

    private MkvToolNixLocator NewLocator(params string[] defaultFolders) => NewLocator(defaultFolders, null);

    private MkvToolNixLocator NewLocator(string[] defaultFolders, TimeSpan? wait)
    {
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(_settings);
        var folders = defaultFolders.ToList();
        return new MkvToolNixLocator(configuration.Object, _runner, new ListLogger(), folders.Count > 0 ? folders : [_temp.Combine("no-default")], wait);
    }
}
