# Developing the plugins

Seven Jellyfin server plugins that share a source-only kit. Each plugin's `README.md` is its user guide and its
`DEVELOPMENT.md` the developer documentation (design, data, API and tests). The root [README.md](README.md) is the
page for people who install the plugins.

| Plugin | Folder | What it does |
| --- | --- | --- |
| Access Roles | `plugins/AccessRoles` | Roles that keep non-admin users out of settings, the Dashboard's data and libraries they may not open ([README](plugins/AccessRoles/README.md), [DEVELOPMENT](plugins/AccessRoles/DEVELOPMENT.md)) |
| Bookmarks And Clips | `plugins/Bookmarks` | Named per-user bookmarks, Bookmarks and Clips rows on a video's page, the My Bookmarks and My Clips pages, and ffmpeg clip extraction ([README](plugins/Bookmarks/README.md), [DEVELOPMENT](plugins/Bookmarks/DEVELOPMENT.md)) |
| Library Maintenance | `plugins/LibraryMaintenance` | Find duplicate movies across your libraries, compare their copies and, on a Windows server, preview moving media ([README](plugins/LibraryMaintenance/README.md), [DEVELOPMENT](plugins/LibraryMaintenance/DEVELOPMENT.md)) |
| Smart Search And Dynamic Collections | `plugins/SmartSearch` | An Advanced Search page with rules over title, year, library and more, saved searches, and dynamic collections (called auto-collections in the code) ([README](plugins/SmartSearch/README.md), [DEVELOPMENT](plugins/SmartSearch/DEVELOPMENT.md)) |
| Tag Cloud | `plugins/TagCloud` | A word cloud of the library's tags, genres, people and studios, counted for each viewer, with saved clouds and a full-screen view ([README](plugins/TagCloud/README.md), [DEVELOPMENT](plugins/TagCloud/DEVELOPMENT.md)) |
| Track Names | `plugins/TrackNames` | Real names for audio tracks, such as the commentary tracks a file calls "ENG - DOLBY"; for administrators, built for Jellyfin 12 only, versions 1.x ([README](plugins/TrackNames/README.md), [DEVELOPMENT](plugins/TrackNames/DEVELOPMENT.md)) |
| User Ratings And Reviews | `plugins/UserRatings` | Five-star ratings with half stars and reviews, shared by every member of the server ([README](plugins/UserRatings/README.md), [DEVELOPMENT](plugins/UserRatings/DEVELOPMENT.md)) |

The folder name is also the plugin's route prefix and assembly name (`Jellyfin.Plugin.<Folder>`); three plugins have a
longer display name.

## Two Jellyfin lines

The released plugins build for two Jellyfin lines from the same sources:

| Line | Build file | Framework | Versions | Built with | Released |
| --- | --- | --- | --- | --- | --- |
| Jellyfin 12.4 | `plugins/<Folder>/build.12.yaml` | `net10.0` | 2.x | `-p:JellyfinTarget=12` | yes |
| Jellyfin 10.11.5 | `plugins/<Folder>/build.yaml` | `net9.0` | 1.x | the default (`JellyfinTarget=10.11`) | no longer |

A plugin's current version is the `version` in its build file. The released versions, with their notes, are in
[manifest.json](manifest.json) and on the repository's
[Releases page](https://github.com/spooneyryan/jellyfin-plugins/releases). The 10.11 line still builds and is tested
in CI, and the catalog keeps the last 1.x version of each plugin for Jellyfin 10.11 servers, but it gets no new
releases. Code that differs between the lines is under `#if JELLYFIN_12`.

A plain `dotnet build` builds the 10.11 line: pass `-p:JellyfinTarget=12` for the released one.

The lines a plugin is built for are the build files in its folder. A new plugin may be built for Jellyfin 12 only: it
has `build.12.yaml` and no `build.yaml` (Track Names). Its projects stay in the solution, and the 10.11 build skips
them: `Directory.Build.props` sets `KitSkipForLine` for a project whose plugin folder (the project's parent, or the one
above it for the tests) has `build.12.yaml` without `build.yaml`, and `Directory.Build.targets` then imports
`kit/build/SkipLine.targets`, which makes Build, Rebuild and VSTest no-ops that say why ("skipped, its plugin isn't
built for Jellyfin 10.11") and refuses Publish and Pack. A project that references a skipped one (Repo.Tests references
every plugin) gets no assembly from it. The repository's checks list the plugins of the line being tested (the line's
build file: `PluginIdentityChecks.FindPluginFolders`), and the scripts do the same: `dev-server.ps1 -Plugins All` and
`Package-Release.ps1` without `-Plugin` take the line's plugins, and naming a plugin on a line it isn't built for is
refused with that reason. Such a plugin has no 10.11 line: its versions are 0.12.x while it is in development, and its
first release is 1.0.0 (Track Names 1.0.0), so its 12.4 line counts from 1.x where the others are at 2.x.
`tests/Repo.Tests/PluginLinesTests` pins the set of plugins built for Jellyfin 12 only (Track Names alone), so a
released plugin's `build.yaml` deleted by mistake fails it, as does a plugin in `manifest.json` for 10.11 without one; a
new plugin built for 12 only is added there. It also runs the module's line functions, `dev-server.ps1`'s refusal,
`Package-Release.ps1`'s selection (`Select-PackagePlugins`) and `SkipLine.targets` on their own.

## What you need

- The .NET 10 SDK. Release zips are built with the exact version in `RELEASE_SDK` in
  [.github/workflows/ci.yml](.github/workflows/ci.yml); another 10.0 SDK builds and tests the same, but its zips are
  not byte for byte the published ones. The test projects roll forward to newer runtimes, so the 10.11 line's tests run
  without the .NET 9 runtime.
- Node.js 22, optional: with it, the tests also run the plugins' and the kit's web script tests.
- Windows, for the sandbox tooling in `scripts/` and the tests that run those scripts. The sandbox writes its
  generated media only on drive C: (`New-SandboxMedia.ps1` refuses any other drive, which may hold a real library),
  and that media lives in the checkout's `.sandbox` folder, so the checkout must be on drive C: for the sandbox.
- The unit tests are run on Windows. Building works on Linux too, and a Linux run of the tests is being brought up in
  CI; until it passes, some tests still assume Windows.

## Building and testing

The released line, Jellyfin 12.4:

```powershell
dotnet build jellyfin-plugins.slnx -c Release -p:JellyfinTarget=12
dotnet test jellyfin-plugins.slnx -c Release -p:JellyfinTarget=12
```

The 10.11 line:

```powershell
dotnet build jellyfin-plugins.slnx -c Release
dotnet test jellyfin-plugins.slnx -c Release
```

Both lines build in one checkout: a 12 build restores and builds into `obj\j12` and `bin\j12`. One project at a time
works the same way, for example
`dotnet test plugins/TagCloud/tests/Jellyfin.Plugin.TagCloud.Tests/Jellyfin.Plugin.TagCloud.Tests.csproj -c Release -p:JellyfinTarget=12`.
The kit's own script tests also run alone: `node --test kit/web/tests/*.test.mjs`.

The build treats warnings as errors, with the .NET analyzers and StyleCop on, so a clean build is the style check.

Access Roles' action-manifest test compares its list of Jellyfin's API actions with a built `Jellyfin.Api.dll`, which
it finds through the `JELLYFIN_API_DLL` variable (CI builds the DLL from Jellyfin's sources at the line's tag). Without
one it skips on your machine and fails in CI. See [plugins/AccessRoles/DEVELOPMENT.md](plugins/AccessRoles/DEVELOPMENT.md).

## Layout

- `Directory.Build.props`: the Jellyfin line (`JellyfinTarget`: `net9.0` or `net10.0`, `JELLYFIN_12`, the `j12` output
  folders, `KitSkipForLine`), nullable, warnings as errors, `AnalysisMode=AllEnabledByDefault` and the StyleCop,
  Serilog and multithreading analyzers for every non-test project. `Directory.Build.targets` refuses any other
  `JellyfinTarget` and skips a plugin's projects on a line it isn't built for.
  `Directory.Packages.props`: central package versions, one set per line, with the server packages pinned to what
  that line's Jellyfin ships; project files carry none. `nuget.config`: nuget.org only.
- `kit/`: the shared kit, compiled into each plugin rather than shipped as a DLL ([kit/README.md](kit/README.md) shows
  how a plugin uses it and documents every part):
  - `build/`: `Kit.props` for plugin projects, `TestSupport.props` for test projects, `SkipLine.targets` for the
    projects of a plugin a line isn't built for.
  - `src/`: the server side: `Api`, `Hosting`, `Web`, `Diagnostics`, `Storage`, `Sqlite` (only with `KitUseSqlite`),
    `Library`, `Users` and `Interop`.
  - `web/`: `kit.js`, `kit.css`, the kit's `anchors.json` and the Node tests.
  - `testsupport/`: compiled into every test project: the plugin identity and API checks, the JSON store conformance
    suite, the web host harness, the web script checks, a fake library and small helpers.
  - `testdata/`: pinned lists and synthetic fixtures.
  - `tests/Kit.Tests`: tests `src/` and `testsupport/`. `VERSION`: the kit's own version.
- `plugins/<Folder>/`: one folder per plugin with its build files (`build.12.yaml`, and `build.yaml` unless it is built
  for Jellyfin 12 only), project, tests, `README.md`, `DEVELOPMENT.md` and `image.png` (its card on the Dashboard's
  Plugins page).
- `branding/`: the sources of the plugins' images and the script that renders them ([branding/README.md](branding/README.md)).
- `scripts/`: deploy, sandbox, check and release tooling ([scripts/README.md](scripts/README.md) documents every script,
  probe and webcheck, and the safety rules): `JellyfinSandbox.psm1` (the module the PowerShell scripts share),
  `dev-server.ps1` and the other sandbox scripts, the headless browser checker `webcheck.mjs` with `webchecks/*.json`,
  the plugins' and the kit's sandbox probes (`*-probe.mjs`), `Package-Release.ps1` and `Test-ReleaseCatalog.ps1` for
  releases ([the release procedure](scripts/README.md#releasing-a-plugin)), `docker-smoke.mjs` (the plugins built for
  Jellyfin 12 loaded in Jellyfin's Docker image), and the optional `Install-RealServer.ps1`, which installs a release
  tag's build on your own server after a cold backup.
- `tests/Repo.Tests`: repository-wide checks: each plugin's build file of the line being built against its source,
  project and assembly (`PluginIdentityTests`), its image (`PluginImageTests`), the kit's adoption and conventions
  (`KitAdoptionTests`, `ApiConventionCoverageTests`, `WebConventionCoverageTests`, `KitUsersCoverageTests`,
  `LoggerCategoryTests`), the server package pins (`ServerPackagePinTests`), the scripts and their safety guards
  (`ScriptsTests`, `SandboxToolingTests`, `SandboxClipPathTests`, `WebAnchorsScriptTests`, `ReleaseInstallTests`,
  `ReleaseInstallReviewTests`, `AccessRolesRecoveryLineTests`), the `je` sandbox fixture (`JeSandboxFixtureTests`),
  and that no file holds an e-mail address or a personal path (`PublicContentGuardTests`).
- `manifest.json`: the plugin repository's catalog, which Jellyfin reads from
  `https://raw.githubusercontent.com/spooneyryan/jellyfin-plugins/main/manifest.json`; each version's zip is the asset of
  the GitHub release of its tag `<folder in lower case>/v<x.y.z>`.
- `.github/`: the workflow, the issue forms, the pull request template, [CONTRIBUTING.md](.github/CONTRIBUTING.md) and
  [SECURITY.md](.github/SECURITY.md).
- `.sandbox/`: local sandbox servers, their media and credentials (gitignored).

## Continuous integration

`.github/workflows/ci.yml` runs for pushes to `main`, pull requests and release tags:

- **test**: on Windows, builds and tests both lines, the PowerShell script tests included.
- **test-linux**: on Linux, builds and tests both lines. It is being brought up: some tests still assume Windows, so
  it can't fail the run yet (`continue-on-error`).
- **docker-smoke**: builds every plugin for Jellyfin 12.4, starts the `jellyfin/jellyfin:12.4` image with them
  installed and checks that each one loads (`scripts/docker-smoke.mjs`).
- **release**: for a pushed tag `<plugin>/v<x.y.z>`, after the tests: packages that plugin, checks the zip against
  `manifest.json`, publishes it as the tag's GitHub release and downloads it back as Jellyfin would. Run by hand
  (Actions, CI, "Run workflow"), the **package** job only packages a chosen plugin and checks it, keeping the zip as
  the run's artifact.

When a test job fails, its test result files are kept as the run's artifact.

## Trying the plugins in a sandbox

A sandbox is a throwaway Jellyfin server on a loopback port, with its data under `.sandbox/<name>`. The sandbox
tooling is Windows-only: it runs `jellyfin.exe` from a Jellyfin program folder you point it at, and refuses an
installed server's data folder and its port 8096. For the released line, unpack Jellyfin 12.4 for Windows anywhere
and pass that folder with `-JellyfinDir`; the sandbox remembers it for its next start.

```powershell
./scripts/dev-server.ps1 -Name bare -JellyfinDir <Jellyfin 12.4 folder> -Background   # our plugins only, on port 8099
./scripts/Initialize-Sandbox.ps1 -Name bare        # wizard, users, media and libraries
node scripts/index-probe.mjs --sandbox bare
node scripts/webcheck.mjs --sandbox bare --steps kit-boot.json
./scripts/Stop-Sandbox.ps1 -Name bare
```

The `bare` sandbox needs nothing but Jellyfin itself. The others (`default`, `je`, `baseurl`, `move`) also copy
community plugins such as File Transformation and Plugin Pages, from the Jellyfin folder's `plugins` or from
`-CommunityFrom <plugins folder>`. [scripts/README.md](scripts/README.md) covers what each sandbox needs, every script
and the safety rules.

## License

GPL-3.0-only (the GNU General Public License, version 3), the license of the Jellyfin packages the plugins build
against. See [LICENSE](LICENSE).
