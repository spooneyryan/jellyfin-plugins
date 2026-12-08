using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.PluginIdentity;
using Xunit;

namespace Jellyfin.Plugins.Repo.Tests;

/// <summary>
/// The Jellyfin lines a plugin is built for, decided by its build files (build.yaml for 10.11, build.12.yaml for 12): the
/// set of plugins built for Jellyfin 12 only is pinned, every plugin in the catalog for 10.11 still has its build.yaml,
/// and the module's functions, dev-server.ps1, Package-Release.ps1's selection and kit/build/SkipLine.targets each follow
/// the files. The scripts run on a temporary repository of three plugins: Old (10.11 only), Both and New (12 only).
/// </summary>
public sealed partial class PluginLinesTests
{
    private static readonly string Root = PluginIdentityChecks.FindRepositoryRoot();

    [Fact]
    public void ThePluginsBuiltForJellyfin12Only_AreExactlyTrackNames()
    {
        // A released plugin whose build.yaml is deleted by mistake would leave the 10.11 build silently: this fails.
        var withoutBuildYaml = Directory.GetDirectories(Path.Combine(Root, "plugins"))
            .Where(d => File.Exists(Path.Combine(d, "build.12.yaml")) && !File.Exists(Path.Combine(d, "build.yaml")))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal);

        Assert.Equal(["TrackNames"], withoutBuildYaml);
    }

    [Fact]
    public void EveryPluginInTheCatalogForJellyfin1011_StillHasItsBuildYaml()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "manifest.json")));
        var folders = Directory.GetDirectories(Path.Combine(Root, "plugins"))
            .SelectMany(d => new[] { "build.yaml", "build.12.yaml" }
                .Select(f => Path.Combine(d, f))
                .Where(File.Exists)
                .Select(f => (Folder: d, Guid: GuidOf(File.ReadAllText(f)))))
            .ToLookup(x => x.Guid, x => x.Folder, StringComparer.OrdinalIgnoreCase);

        var checkedPlugins = 0;
        foreach (var plugin in manifest.RootElement.EnumerateArray())
        {
            var guid = plugin.GetProperty("guid").GetString()!;
            var for1011 = plugin.GetProperty("versions").EnumerateArray().Any(v => v.GetProperty("targetAbi").GetString()!.StartsWith("10.11.", StringComparison.Ordinal));
            if (!for1011)
            {
                continue;
            }

            var folder = Assert.Single(folders[guid].Distinct());
            var buildYaml = Path.Combine(folder, "build.yaml");
            Assert.True(File.Exists(buildYaml), $"{plugin.GetProperty("name").GetString()} is in manifest.json for Jellyfin 10.11, but {folder} has no build.yaml.");
            Assert.Equal(guid, GuidOf(File.ReadAllText(buildYaml)), StringComparer.OrdinalIgnoreCase);
            checkedPlugins++;
        }

        Assert.True(checkedPlugins >= 6, $"Only {checkedPlugins} plugins of manifest.json are for 10.11.");
    }

    [Fact]
    public async Task GetPluginLines_ReadsTheBuildFiles_InOrder()
    {
        using var temp = new TempDirectory();
        string Folder(string name, params string[] files)
        {
            var folder = Path.Combine(temp.Path, name);
            Directory.CreateDirectory(folder);
            foreach (var file in files)
            {
                File.WriteAllText(Path.Combine(folder, file), "name: x\n");
            }

            return folder;
        }

        var cases = new (string Folder, string Expected)[]
        {
            (Folder("none"), string.Empty),
            (Folder("old", "build.yaml"), "10.11"),
            (Folder("both", "build.yaml", "build.12.yaml"), "10.11,12"),
            (Folder("new", "build.12.yaml"), "12"),
            (Folder("later", "build.13.yaml", "build.12.yaml"), "12,13"),
            (Folder("odd", "build.11.yaml", "build.x.yaml", "build.12.yml", "build.12.yaml.bak"), string.Empty),
        };

        var run = await WindowsPowerShell.RunWithModuleAsync(string.Concat(cases.Select(c => $"[Console]::Out.WriteLine((@(Get-PluginLines -Path '{c.Folder}') -join ','))\n")));

        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Equal(cases.Select(c => c.Expected), run.StandardOutput.Split('\n').Take(cases.Length).Select(l => l.TrimEnd('\r')));
    }

    [Fact]
    public async Task GetPluginFolders_AndGetPluginBuildInfo_FollowTheBuildFiles()
    {
        using var temp = new TempDirectory();
        var repo = Repository(temp.Path);

        var run = await WindowsPowerShell.RunWithModuleAsync(
            $"$repo = '{repo}'\n"
            + "function Say([string] $text) { [Console]::Out.WriteLine($text) }\n"
            + "Say ('any: ' + ((Get-PluginFolders -RepoRoot $repo) -join ','))\n"
            + "Say ('10.11: ' + ((Get-PluginFolders -RepoRoot $repo -JellyfinTarget 10.11) -join ','))\n"
            + "Say ('12: ' + ((Get-PluginFolders -RepoRoot $repo -JellyfinTarget 12) -join ','))\n"
            + "foreach ($plugin in 'Old', 'Both', 'New', 'new') { $info = Get-PluginBuildInfo -Plugin $plugin -RepoRoot $repo; Say ('default ' + $plugin + ': ' + $info.Folder + ' ' + $info.JellyfinTarget + ' ' + $info.YamlName) }\n"
            + "$info = Get-PluginBuildInfo -Plugin Both -RepoRoot $repo -JellyfinTarget 12; Say ('Both 12: ' + $info.YamlName + ' ' + $info.Version)\n"
            + "foreach ($call in @(@('New', '10.11'), @('Old', '12'), @('Gone', ''))) {\n"
            + "    try { $null = Get-PluginBuildInfo -Plugin $call[0] -RepoRoot $repo -JellyfinTarget $call[1]; Say ('no refusal: ' + $call[0]) }\n"
            + "    catch { Say ('refused: ' + $_.Exception.Message) }\n"
            + "}\n");

        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Equal(
            [
                "any: Both,New,Old",
                "10.11: Both,Old",
                "12: Both,New",
                "default Old: Old 10.11 build.yaml",
                "default Both: Both 10.11 build.yaml",
                "default New: New 12 build.12.yaml",
                "default new: New 12 build.12.yaml",
                "Both 12: build.12.yaml 2.0.0.0",
                $"refused: New isn't built for Jellyfin 10.11: {repo}\\plugins\\New has no build.yaml (it is built for Jellyfin 12).",
                $"refused: Old isn't built for Jellyfin 12: {repo}\\plugins\\Old has no build.12.yaml (it is built for Jellyfin 10.11).",
                $"refused: Unknown plugin 'Gone': {repo}\\plugins\\Gone\\build.yaml not found. Known: Both, New, Old.",
            ],
            run.Lines);
    }

    [Fact]
    public async Task PackageRelease_PackagesEveryPluginBuiltForTheLine_AndOnlyWhatIsNamed()
    {
        using var temp = new TempDirectory();
        var repo = Repository(temp.Path);
        var noJellyfin = Path.Combine(temp.Path, "no-jellyfin");

        var run = await WindowsPowerShell.RunWithModuleAsync(
            $"$repo = '{repo}'\n"
            + "function Say([string] $text) { [Console]::Out.WriteLine($text) }\n"
            + "function Show($s) { Say ($s.JellyfinTarget + ': ' + ($s.Plugins -join ',')) }\n"
            + "Show (Select-PackagePlugins -RepoRoot $repo -JellyfinTarget 10.11)\n"
            + "Show (Select-PackagePlugins -RepoRoot $repo -JellyfinTarget 12)\n"
            + $"Show (Select-PackagePlugins -RepoRoot $repo -JellyfinDir '{noJellyfin}')\n"
            + "Show (Select-PackagePlugins -RepoRoot $repo -Plugin new, OLD -JellyfinTarget 12)\n"
            + "try { $null = Select-PackagePlugins -RepoRoot $repo -Plugin Gone; Say 'no refusal' } catch { Say ('refused: ' + $_.Exception.Message) }\n");

        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Equal(
            [
                "10.11: Both,Old",
                "12: Both,New",
                "10.11: Both,Old",

                // Named plugins are packaged as named; one not built for the line is refused later, by Get-PluginBuildInfo.
                "12: New,Old",
                "refused: Unknown plugin 'Gone'. Known: Both, New, Old.",
            ],
            run.Lines);

        // Package-Release.ps1 takes its selection from the function, with every argument that decides it.
        var script = await File.ReadAllTextAsync(Path.Combine(Root, "scripts", "Package-Release.ps1"), TestContext.Current.CancellationToken);
        Assert.Contains("$selection = Select-PackagePlugins -RepoRoot $repo -Plugin $Plugin -Tag $Tag -JellyfinTarget $JellyfinTarget -JellyfinDir $JellyfinDir", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Get-PluginFolders", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevServer_RefusesAPluginNotBuiltForItsJellyfin_AndAnUnknownOne()
    {
        // The real dev-server.ps1 and module in a copy of the repository layout, with a stand-in Jellyfin folder (an empty
        // jellyfin.exe, so the line is 10.11): naming New, built for Jellyfin 12 only, is refused before anything is built.
        using var temp = new TempDirectory();
        var repo = Repository(temp.Path);
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        foreach (var file in new[] { "dev-server.ps1", "JellyfinSandbox.psm1", "Deploy-Plugin.ps1" })
        {
            File.Copy(Path.Combine(Root, "scripts", file), Path.Combine(repo, "scripts", file));
        }

        var server = Path.Combine(temp.Path, "server");
        Directory.CreateDirectory(Path.Combine(server, "jellyfin-web"));
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(server, "jellyfin.exe"), string.Empty, token);
        await File.WriteAllTextAsync(Path.Combine(server, "ffmpeg.exe"), string.Empty, token);
        await File.WriteAllTextAsync(Path.Combine(server, "jellyfin-web", "index.html"), "<html></html>", token);

        var devServer = Path.Combine(repo, "scripts", "dev-server.ps1");
        string Start(string plugins) => $"try {{ & '{devServer}' -Name linetest -Port {FreePort()} -Plugins {plugins} -Community None -NoBuild -Background -JellyfinDir '{server}' 6>&1 | Out-Null; [Console]::Out.WriteLine('started') }}\n"
            + "catch { [Console]::Out.WriteLine('stopped: ' + $_.Exception.Message) }\n";

        var notForTheLine = await WindowsPowerShell.RunWithModuleAsync(Start("New"));
        var unknown = await WindowsPowerShell.RunWithModuleAsync(Start("Gone"));

        Assert.True(notForTheLine.ExitCode == 0, notForTheLine.Output);
        Assert.Equal($"stopped: New isn't built for Jellyfin 10.11, the Jellyfin in {server}. Built for it: Both, Old.", Assert.Single(notForTheLine.Lines));
        Assert.Equal("stopped: Unknown plugin 'Gone'. Known: Both, New, Old.", Assert.Single(unknown.Lines));
        Assert.False(Directory.Exists(Path.Combine(repo, ".sandbox", "linetest", "data", "plugins", "New_0.12.1.0")));
    }

    [Fact]
    public async Task SkipLineTargets_MakeAPluginBuiltForJellyfin12Only_ANoOpIn1011_AndPublishOrPackAnError()
    {
        var plugin = Path.Combine(Root, "plugins", "TrackNames", "Jellyfin.Plugin.TrackNames", "Jellyfin.Plugin.TrackNames.csproj");
        var tests = Path.Combine(Root, "plugins", "TrackNames", "tests", "Jellyfin.Plugin.TrackNames.Tests", "Jellyfin.Plugin.TrackNames.Tests.csproj");
        var released = Path.Combine(Root, "plugins", "Bookmarks", "Jellyfin.Plugin.Bookmarks", "Jellyfin.Plugin.Bookmarks.csproj");

        // The evaluation: skipped on 10.11 only, and only the plugin built for Jellyfin 12 only.
        Assert.Equal("true", (await DotNetAsync("msbuild", plugin, "-getProperty:KitSkipForLine", "-p:JellyfinTarget=10.11")).Output.Trim());
        Assert.Equal("true", (await DotNetAsync("msbuild", tests, "-getProperty:KitSkipForLine", "-p:JellyfinTarget=10.11")).Output.Trim());
        Assert.Equal(string.Empty, (await DotNetAsync("msbuild", plugin, "-getProperty:KitSkipForLine", "-p:JellyfinTarget=12")).Output.Trim());
        Assert.Equal(string.Empty, (await DotNetAsync("msbuild", released, "-getProperty:KitSkipForLine", "-p:JellyfinTarget=10.11")).Output.Trim());

        // The targets (no restore, so nothing is written): Build and VSTest say they skip.
        var build = await DotNetAsync("msbuild", plugin, "-t:Build", "-p:JellyfinTarget=10.11", "-nologo");
        Assert.True(build.ExitCode == 0, build.Output);
        Assert.Contains("Jellyfin.Plugin.TrackNames: skipped, its plugin isn't built for Jellyfin 10.11", build.Output, StringComparison.Ordinal);

        var test = await DotNetAsync("msbuild", tests, "-t:VSTest", "-p:JellyfinTarget=10.11", "-nologo");
        Assert.True(test.ExitCode == 0, test.Output);
        Assert.Contains("Jellyfin.Plugin.TrackNames.Tests: skipped, its plugin isn't built for Jellyfin 10.11.", test.Output, StringComparison.Ordinal);

        // The SDK's Publish and Pack, which would otherwise succeed with nothing (IsPublishable and IsPackable false).
        foreach (var target in new[] { "Publish", "Pack" })
        {
            var refused = await DotNetAsync("msbuild", plugin, "-t:" + target, "-p:JellyfinTarget=10.11", "-nologo");
            Assert.NotEqual(0, refused.ExitCode);
            Assert.Contains("Jellyfin.Plugin.TrackNames isn't built for Jellyfin 10.11", refused.Output, StringComparison.Ordinal);
        }
    }

    // A repository of three plugins with real build files: Old (build.yaml), Both (build.yaml and build.12.yaml) and New
    // (build.12.yaml only), and a plugins\Notes folder without a build file.
    private static string Repository(string parent)
    {
        var repo = Path.Combine(parent, "repo");
        var bookmarks = Path.Combine(Root, "plugins", "Bookmarks");
        var trackNames = Path.Combine(Root, "plugins", "TrackNames");
        void Copy(string from, string plugin, string file)
        {
            Directory.CreateDirectory(Path.Combine(repo, "plugins", plugin));
            File.Copy(Path.Combine(from, file), Path.Combine(repo, "plugins", plugin, file));
        }

        Copy(bookmarks, "Old", "build.yaml");
        Copy(bookmarks, "Both", "build.yaml");
        Copy(bookmarks, "Both", "build.12.yaml");
        Copy(trackNames, "New", "build.12.yaml");
        Directory.CreateDirectory(Path.Combine(repo, "plugins", "Notes"));

        // Both's 12 version, so the test reads it from the right file.
        var both12 = Path.Combine(repo, "plugins", "Both", "build.12.yaml");
        File.WriteAllText(both12, VersionLine().Replace(File.ReadAllText(both12), "version: \"2.0.0.0\"", 1));
        return repo;
    }

    private static string GuidOf(string yaml) => GuidLine().Match(yaml).Groups[1].Value;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<(int ExitCode, string Output)> DotNetAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Root };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // MSBuild's node reuse would leave a build server behind the test run.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, (await output) + (await error));
    }

    [GeneratedRegex(@"^guid:\s*""?([0-9a-fA-F-]{36})""?", RegexOptions.Multiline)]
    private static partial Regex GuidLine();

    [GeneratedRegex(@"^version:\s*""?[0-9.]+""?", RegexOptions.Multiline)]
    private static partial Regex VersionLine();
}
