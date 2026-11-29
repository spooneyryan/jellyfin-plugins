# Bookmarks And Clips: developer reference

Bookmarks And Clips is a Jellyfin plugin. Each user can bookmark moments in movies and episodes, name them, find them
again on pages of their own, and cut a bookmarked range into a clip file with Jellyfin's ffmpeg. This file is the
technical reference for developers and for admins who want more than the user [README.md](README.md) gives.

## Release lines

| Line | Jellyfin | Framework | Built with | Released |
| --- | --- | --- | --- | --- |
| 2.x | 12.4 | `net10.0` | `-p:JellyfinTarget=12` (`build.12.yaml`) | yes |
| 1.x | 10.11.5 and later 10.11.x | `net9.0` | the default (`build.yaml`) | no: it still builds and its tests still run, but no new 1.x release is made |

Both lines come from the same source. The assembly, plugin GUID (`d0ee1b2a-7f71-4654-8ff2-163a81441b03`), routes,
settings and data files are the same on both. On a Jellyfin line it wasn't built for, the plugin logs one error
(`Jellyfin.Plugin.Bookmarks.Kit.AbiGuard`), adds nothing to the web client, never opens its data, and every endpoint
answers 503.

## Building and testing

The plugin is built inside this monorepo, with the root settings and the shared kit (`kit/build/Kit.props`;
[kit/README.md](../../kit/README.md)). Warnings are errors. From the repository root:

```powershell
# 2.x, Jellyfin 12.4
dotnet build plugins/Bookmarks/Jellyfin.Plugin.Bookmarks -c Release -p:JellyfinTarget=12
dotnet test  plugins/Bookmarks/tests/Jellyfin.Plugin.Bookmarks.Tests -c Release -p:JellyfinTarget=12

# 1.x, Jellyfin 10.11
dotnet build plugins/Bookmarks/Jellyfin.Plugin.Bookmarks -c Release
dotnet test  plugins/Bookmarks/tests/Jellyfin.Plugin.Bookmarks.Tests -c Release
```

Run one `dotnet` command at a time.

- With Node on the PATH, `dotnet test` also checks the built web script (`node --check`, the kit's checks, and the
  `Web/*.test.mjs` suites in the kit's fake page). Without Node, those tests are skipped.
- The ffmpeg tests use `BOOKMARKS_TEST_FFMPEG`, else an installed Jellyfin's ffmpeg, else the one on the PATH. They are
  skipped when there is none.
- The timing tests and `ScriptNodeTests_Pass` can fail on a busy machine. Run them once more before you look for a bug.

### The developer demos switch

The kit's developer demos are the identity, library-change, library and user-data demos, the two demo pages and the
developer clock. They exist for the sandbox probes in `scripts/` and for the tests that exercise the kit through them.

`KitDemos.props` sets `IncludeKitDemos`. It is true by default in a Debug build and false in a Release build, which is
the one that is packaged. When it is true, the symbol `KIT_DEMOS` is defined and the demo controllers, services and
settings are compiled in. Release builds don't have the demo routes (`/Bookmarks/Admin/*Demo/...`) or the developer
settings. A settings file that still has those settings loads fine: the XML serializer skips elements it doesn't know.

To run the demo tests in a Release build:

```powershell
dotnet test plugins/Bookmarks/tests/Jellyfin.Plugin.Bookmarks.Tests -c Release -p:IncludeKitDemos=true
dotnet test plugins/Bookmarks/tests/Jellyfin.Plugin.Bookmarks.Tests -c Release -p:IncludeKitDemos=true -p:JellyfinTarget=12
```

A Debug build (what the sandbox scripts deploy) has the demos without the switch.

### Code layout

**Server** (`Jellyfin.Plugin.Bookmarks/`):

- `Api/` holds the controllers. They work through public interfaces (`IBookmarkManager`, `IBookmarkRecordsAdmin`,
  `IBookmarkQuery`, `IBookmarkPreferences`, `IBookmarkClips`, `IBookmarkAdminClips`, `IBookmarkJeImport`,
  `IBookmarkAdminTools`) and answer with DTOs (`Api/Models`). Records, the store, the mapper and every implementation are
  internal, and no controller touches a record (`Api/PublicBoundaryTests`).
- `Storage/` has the store, the schema migration and `BackgroundWriteGate`.
- `Clips/` has the clip worker (`ClipExtractionService`), file operations (`ClipFileOps` over `IClipFileSystem`), the
  free-space guard (`ClipStorageGuard`), the `.partial` janitor, the missing-clip sweep, renames, queries, artwork,
  playlist exports and the ffmpeg runner and command builders.
- The other folders are `Services/`, `Import/` (Jellyfin Enhanced), `Library/`, `Tasks/` and `Integration/`.

**Web** (`Web/js/*.js`, joined in name order into one script in the DLL, on the kit's `kit.js` and `kit.css`):

- `10-selectors.js` finds jellyfin-web's elements by the names in `Web/anchors.json`.
- Then come the API, editor, lists, name dialog, player and frame stepping, timeline and the details page's rows.
- The pages are `60-page-bookmarks.js`, `70-page-clips.js` and `75-page-clips-admin.js`. The page demo and
  `90-main.js` come last.
- Styles are in `Web/css/bookmarks.css`. The settings page is `Configuration/configPage.html`, an inline plugin
  configuration page.

Client errors go through `kit.report`.

## Logging

Every logger category starts with `Jellyfin.Plugin.Bookmarks`. To see the Debug lines, override that category in
Jellyfin's `logging.json`, in its configuration folder (`/etc/jellyfin` for the Debian package, `/config/config` in the
official Docker image, `C:\ProgramData\Jellyfin\Server\config` for the Windows installer). Create the file if it isn't
there. Jellyfin reloads it without a restart.

```json
{
  "Serilog": {
    "MinimumLevel": {
      "Override": {
        "Jellyfin.Plugin.Bookmarks": "Debug"
      }
    }
  }
}
```

The same works as an environment variable, read at start:
`JELLYFIN_Serilog__MinimumLevel__Override__Jellyfin.Plugin.Bookmarks=Debug`.

**What the log holds:**

- Every line is structured, with ids rather than text. At Information and above there is never a bookmark's name or
  note, a clip file's path (which holds the name), or a token.
- A clip folder's path and a clip file's path appear only at Debug. A Warning about a clip folder gives the reason with
  the folder replaced by `<clip folder>` and a file by `<clip file>` (`ClipFiles.DescribeFolderError`,
  `DescribeFileError`).
- Admin actions name the acting user as `{UserId}` ("An admin ({UserId}) ..."). The owner of a clip someone else
  acted on is `{OwnerId}`, whoever acted: an admin, an API key (named by its name, `{ApiKey}`) or a user that no longer
  exists (`{CallerId}`). This is the convention of all six plugins. In the lines about someone else's clip ("Admin {UserId}
  downloaded the clip of bookmark {BookmarkId} of user {OwnerId}", "The API key {ApiKey} deleted the clip ... of user
  {OwnerId}" and the like) it is a change from earlier versions, where `{UserId}` was the clip's owner: a log query or
  alert that finds a user's clips by `UserId` should use `OwnerId`.
- Every ffmpeg run has a start line and an end line at Information, with the job and its id ("clip of bookmark <id>",
  "playlist export <id>"), ffmpeg's exit code and the time it took (`Clips/FfmpegRunLog`). The command line is logged
  at Debug, quoted so it can be pasted into a shell.
- Every change to a clip file is logged with its outcome. A move, replace, rename or delete is logged at Debug, with
  its paths. A user's or admin's delete is logged at Information, with ids.
- The free-space guard's refusals name the job ("Refused a playlist export <id>: ..."). A size estimate that is only
  shown, not asked for, logs nothing.
- The daily maintenance steps, the `.partial` janitor, the pending deletes and the rename recovery each log one
  summary line with counts and the time taken.

## Privacy

- **Bookmarks belong to their owner.** Names, notes, positions and clips are shown and changed only for their owner.
  Another user's id answers 404, just like an id that doesn't exist. Admins see per-user counts in Diagnostics, never a
  name, note or video.
- **What an admin can still read**, because it is on the server:
  - an export, which holds every user's names and notes, so keep it as safe as a database backup;
  - the clip files on disk, one folder per user, named after the bookmark's name, the video and the range
    (`Bank job - Heat (1995) [01.52.10-01.55.00].mp4`);
  - the Jellyfin Enhanced import report's labels.

  A new clip file is never named after a note. An older file of an unnamed bookmark keeps the start of its note in its
  name until its owner renames it.
- **The admins' All users view** (My Clips) shows every user's clips, with the owner, the bookmark's name and the
  file's full path. Admins can preview, download, cancel and delete there, nothing else.
  - It lists clips of videos the admin can open. Clips of videos gone from the library are listed only for admins with
    access to every library.
  - It never shows a note: the server sends none, and its search skips notes.
  - `AdminsCanManageAllClips` turns the view off.
- **Clips in a library are visible to everyone who can open that library.** The default clip folder is outside every
  library.
- **A deleted user's text is removed** from the data, its `.bak` and the archive, under every policy. Older snapshots
  keep it until they rotate out. A kept clip file still carries the name in its file name and title.
- **Library access is the user's own.** The pages ask the library, as the user, whether each video shown can be
  opened, and load a poster only for those. They never call `/Items?Ids=` or `/Items/Latest`, which skip library access.
- **On the device** the only thing kept is a user's own shortcut (`localStorage`). Naming preferences are kept on the
  server.
- **No outside services** are used.

## Requirements

- Jellyfin 12.4 for 2.x, or 10.11.5 or a later 10.11.x for 1.x. No other plugin is needed.
- The script reaches the web client through the kit's `index.html` middleware. File Transformation and JavaScript
  Injector aren't needed.
- **Clips** need the user's **Allow media downloading** permission, and an ffmpeg that Jellyfin has found.
  - **Fast** clips need only ffmpeg.
  - **Accurate** clips need the `libx264` and `aac` encoders.
  - **Playlist exports** need those encoders and ffmpeg 7 or later (they read their filter graph from a file).

  Jellyfin's own build (jellyfin-ffmpeg) has all of these. When ffmpeg lacks one, Bookmarks says so plainly before it
  queues anything, logs a Warning with the reason, and lists it in Diagnostics (`Ffmpeg`: `Configured`, `Version`,
  `Encoders`, `Problems`).
- Optional:
  - **Plugin Pages**, for menu links;
  - **Jellyfin Enhanced** 12.8 to 12.12, as an import source (the checklist covers 12.11 and 12.12);
  - **Library Maintenance**, for its move journal.

## Installing and upgrading

1. Stop Jellyfin. It locks plugin DLLs, and a running server's files aren't a reliable backup.
2. Back up `<data dir>/data/bookmarks` and `<data dir>/plugins/configurations/Jellyfin.Plugin.Bookmarks.xml`. If the
   clips matter, back up your own clip folder too.
3. Replace the plugin's folder under `<data dir>/plugins` with the release zip's contents. Leave `data/bookmarks` and
   the settings file alone.
4. Make sure every library drive and the clip folder's drive are mounted before you start. Bookmarks copes with a
   missing drive, but Jellyfin's own clean-up may remove its data for a library folder it can't find.
5. Start Jellyfin, and reload every open web client tab.
6. Check the plugin's Diagnostics tab. It should show the version and Jellyfin line, the file Ok at schema 2, the clip
   folder without warnings, and "Clip file renames not finished: none."

**Don't use Disable** on Jellyfin 10.11's Plugins page: the next start deletes a disabled plugin's folder. Untick
**Add the bookmark controls to the web client** instead.

**Going back to an earlier version.** Stop Jellyfin, put the earlier version's plugin folder back, and start Jellyfin.
Don't put `data/bookmarks` back unless you mean to lose everything bookmarked since. Before going back to a version
without clip renames, Diagnostics must say "Clip file renames not finished: none." A version that knows no rename notes
would read such a clip as one without its file.

### The upgrade from 1.0

Bookmarks 1.0 wrote schema 1. The first time a schema 1 file is read, it is upgraded once:

- The file is first copied to `bookmarks.json.v1-<yyyyMMddHHmmss>` (through `.tmp`, so the copy is complete). The plugin
  never deletes the copy.
- A one-line note of at most 100 characters becomes the bookmark's name.
- The item type and provider ids become the identity, which the backfill then completes. A bookmark whose video was
  already gone gets no runtime. It stays "Not in library" and is never moved onto another copy of the video.
- `ClipRoots` gets the default folder, the configured folder and every clip file's folder. `KnownUsers` gets the
  owners' names.
- The result is saved at once. If the upgrade is interrupted, it runs again at the next start.
- If the file can't be converted faithfully (for example, a repeated property), nothing changes and the data is
  `MigrationFailed`. The log names the step.

### Going back to 1.0

Stop Jellyfin. Install 1.0.0 (its web UI needs File Transformation) and remove the current plugin folder. Then replace
`data/bookmarks/bookmarks.json` with the `.v1-*` copy the upgrade named, and start Jellyfin.

Everything since the upgrade is lost. Clip files written since then stay in the clip folder, untracked.
`scripts/bookmarks-upgrade-probe.mjs` checks both directions in a sandbox.

## Settings

Find them in Dashboard, Plugins, Bookmarks And Clips. The page has three tabs:

- **Settings**;
- **Data**: the Jellyfin Enhanced import and checklist, export, import, snapshots, maintenance and unknown users;
- **Diagnostics**.

Banners above the tabs show read-only data, data recovered or started empty, stored users that don't match the
server, and Jellyfin Enhanced's bookmarks still on.

| Setting | Default and effect |
| --- | --- |
| `EnableWebUi` | On. Off: no bookmark UI from the next page load; the API keeps working. |
| `ReportWebAnchorProblems` | On: browsers' reports of missing web client parts are logged once and listed in Diagnostics. |
| `EnableBookmarksPage`, `EnableClipsPage` | On. Off (read per request): no links, the route says it is turned off, `Pages.*` is false. For My Clips, it also sets the delete dialogs' default. |
| `PageHostMode` | `FallbackOnly` (Library tools), `Auto` (Plugin Pages' section when it shows a page) or `PluginPagesOnly`. The Plugin Pages modes need that plugin and a restart. |
| `RegisterPluginPages` | On: used in the Plugin Pages modes, after a restart. |
| `ShowFallbackNav` | On: the Library tools section. |
| `ShowPlayerButtons` | On. Off: no player buttons, but the shortcut still works. |
| `BookmarkNowShortcut` | `Shift+B`. Any key with modifiers, or empty for none. Checked as it is typed against the player's and Jellyfin Enhanced's keys (a reserved key saves with a warning), and saved normalised. |
| `AskForNameDefault` | Off. |
| `SuggestChapterNames` | On. |
| `ShowJellyfinEnhancedBanner` | On. |
| `DeletedUserPolicy` | `KeepAsOrphan`: bookmarks without a clip file are deleted, and those with one are kept as clip-only tombstones. `Delete`: everything goes, with the files. `Anonymize`: the same as `KeepAsOrphan`. |
| `DetachedRetentionDays` | 0: bookmarks of missing videos are kept for good. N: archived after N days, and brought back when the video returns. Never deleted on a timer, and a bookmark with a clip file is never archived. |
| `SnapshotsToKeep` | 7 daily snapshots; 0 for none. |
| `EnableClips` | On. |
| `AdminsCanManageAllClips` | On: the All users view and the admin clip routes. Off: those routes answer 403; the totals and Diagnostics stay. |
| `ClipOutputPath` | Empty: `<data dir>/data/bookmarks/clips`. Otherwise a full folder path ("The clip folder"). Free space shows under the field. |
| `MinFreeSpaceMegabytes` | 2048: the reserve ("Free space"); 0 for none. |
| `OrganizeClipsByUser` | On: one sub-folder per user. |
| `GiveClipsVideoArtwork` | On: each clip gets its video's artwork beside it ("Clip artwork"). Off: nothing new is written, but orphaned artwork is still deleted. |
| `UseClipFirstFrameAsThumbnail` | On: each clip's first frame is its `-poster.jpg` and `-thumb.jpg`. Off: the video's Primary and Thumb images are used instead. |
| `DefaultClipMode` | `Accurate`. |
| `MaxClipDurationSeconds` | 600 (0: no limit). |
| `MaxConcurrentClips` | 1 (takes effect after a restart). |
| `CleanUpPartialFilesOnStartup` | On ("Unfinished clip files"). |
| `MissingClipRetentionDays` | 30 ("Missing clip files"). 0 keeps them for good; at most 36500 (a larger value is stored as 36500, a negative one as 0). |
| `VideoPreset`, `VideoCrf`, `MaxVideoHeight`, `AudioBitrateKbps`, `AudioChannels` | Accurate encoding: `veryfast`, 20, 0 (the source's height), 192, 2. Not on the page. |

The developer settings exist only in a build with the demos and are never on the page: `EnablePageDemo`,
`EnableDemoPageB`, `EnableIdentityDemo`, `EnableUserDataDemo`, `EnableLibraryChangeDemo`, `EnableLibraryDemo` and
`DeveloperClockOffsetDays`.

### The clip folder

Keep the default unless clips should be browsable in Jellyfin. If they should:

- Use a folder of its own, on a drive with plenty of free space, outside every library's folder.
- Add a **Home Videos and Photos** library for exactly that folder.
- **Never use a Movies or TV library.** The field and Diagnostics warn about it (`InVideoLibrary`). Jellyfin would
  match clips to the real film and show them as its duplicates.
- **Everyone who can open the clip library sees every user's clips.** For privacy, keep the default, or give each user
  a library over their own sub-folder.
- In one library over all the sub-folders, a user named like an extras folder (`Other`, `Extras`, `Clips`, `Shorts`,
  `Scenes` and so on) has their clips hidden as extras.

The folder must be a full path (`D:\Clips`, `/media/clips`). A relative path is refused: the field warns
(`NotAFullPath`), and clips aren't made until the path is fixed. Every clip folder ever used stays recorded, so
changing the setting keeps older clips working. **Moving a clip folder isn't supported**: a clip's record holds its
full path, so clips moved by hand read as missing. Keep the folder at its path (in Docker, keep the same mount point
inside the container).

## Linux and Docker

The plugin runs the same on Windows, Linux and in Docker. Where the platforms differ:

- **File names.** Linux file systems allow 255 bytes in a name, not 255 characters. Each part of a clip's name (the
  bookmark's name, the video's name, a user's folder) is cut to at most 88 UTF-8 bytes, on a whole character, as well
  as to its length in characters. Latin names reach the character limit first; long Cyrillic, Greek, Chinese or
  Japanese names reach the byte limit. A user's folder that earlier versions made from the whole name (cut by
  characters only) is kept while it is there (`ClipFileNaming.UserFolder`), so that user's new clips and exports go
  where the old ones are. Clip and export file names made earlier keep their names; only new ones are cut by bytes.
- **Error codes.** An I/O error carries a Windows HRESULT on Windows and a raw errno on Linux (`IoErrors`). "Already
  exists" is errno 17. "Disk full" is 28 (ENOSPC), or 122 (EDQUOT; 69 on macOS) for a quota. A mount that is gone is
  2, 6, 19, 107, 112 or 116. ffmpeg's "no space" exit code is -28 on Windows and 228 on Linux. Both sets are accepted
  on every platform; they don't overlap.
- **Free space.** On Windows, free space is read with `GetDiskFreeSpaceExW` on the nearest existing folder. On Linux,
  the volume is the longest mount point (from `DriveInfo.GetDrives()`) that the clip folder is under, never the
  per-user folder itself.
- **Links and mount points.** The rule "no link on the way to a clip file" checks for reparse points on Windows (which
  include junctions and mount points) and symbolic links on Linux. A Linux bind mount or network mount isn't a link, so
  a clip folder on one is reached like any other folder. Paths are compared as the file system does: case-sensitively
  on most Linux file systems.
- **Flushing.** A clip file is flushed before the data names it. On Linux, the file is flushed but its folder entry is
  not (no `fsync` of the folder), so a power loss right after a rename may leave the old name. The rename note covers
  this at the next start ("Clip file renames").
- **Docker.** The data folder is `/config/data/bookmarks` in the official image, and Jellyfin's image includes
  jellyfin-ffmpeg. The clip folder must be a path inside the container, on a volume, or the clips are lost with the
  container.

**Check on a real Linux server** (the unit tests don't cover these):

- a clip with a long non-Latin name;
- a clip folder on a second disk that fills up while a clip is made;
- a clip folder on a mount that is removed while the server runs;
- a rename followed by a hard power-off;
- Diagnostics' `Ffmpeg` with a system ffmpeg in place of jellyfin-ffmpeg.

## Limits

| What | Limit | Over it |
| --- | --- | --- |
| A name | 100 UTF-16 code units, one line | 400 |
| A note | 500 UTF-16 code units | 400 |
| A bookmark's `MediaSourceId` | 64 characters | 400 |
| Bookmarks per user | 10,000 live bookmarks | 409 |
| A request body | 64 KB (the import 100 MB, the client report 16 KB) | 413 |
| A bulk delete | 1 to 200 ids | 400 |
| A list page | 1 to 200 | 400 |
| Clip folders recorded | 50 | the 51st fails its job |
| Pending file deletes | 1,000 | |
| Playlist exports | 100 videos; three waiting or running per user | 400, 409 |

## Backups: export, import, snapshots

Jellyfin's backups leave plugin data out, so the **Data** tab has Bookmarks' own:

- **Export** writes `bookmarks-export-<yyyyMMdd-HHmmss>.json`, in the kit's envelope (`jellyfin-plugin-export/1`).
  - It holds the whole bookmark file, the archive, the users and their names, and the settings for reference. It never
    holds the clip files.
  - It is downloaded with the session's authorization, not a token in a link.
- **Import** offers **Merge** (adds new, updates older, removes nothing) or **Replace**. Users are matched **by id**
  (this server) or **by name** (another server; a deleted user is never matched). Run a dry run first; the real import
  takes a snapshot before it writes.
  - Clip paths are kept only inside this server's clip folders, so an export can never make the server serve or delete
    other files.
  - This server's clip folders, waiting deletes, preferences and ledger stay as they are. Settings are never applied.
  - It is refused while clips are being made. An exported clip job comes in as failed, with its earlier file.
- **Snapshots** are taken daily, and before an import, a restore, a user deletion, the policy, *Remap by name* or a
  purge. **Restore** first takes a snapshot of the current data, then makes the snapshot's bookmarks the current ones.
  - The current clip folders and waiting deletes are kept. The snapshot's clip jobs end as failed.
  - It is refused while clips are being made, or while the data is read-only (but see the next item). A newer or
    unreadable snapshot can't be restored.
- **Missing or unreadable data** (`DataMissing`, `DataUnreadable`) has two ways out: **Restore** a snapshot (one copied
  into `data/bookmarks/snapshots` from your own backup is listed too) or **Start empty**. Bookmarks never starts empty
  by itself.
  - The unreadable file is kept as `bookmarks.json.corrupt-<yyyyMMddHHmmss>`, and the snapshots are kept until one is
    restored.
  - A Warning names the admin, and everything works again at once.
  - A readable file put back in the meantime wins: "restart the server to use it".
- **Deleted users**: while `kit-users.json` can't be read, **Start the list empty** is offered.
- **Run the daily maintenance now.**
- **Users this server doesn't know** lists bookmarks of unknown ids, with the names last seen.
  - **Remap by name** shows a dry run first. The page sends that dry run's plan token with the real run (`ifPlan`), so
    the real run writes only the plan the admin saw, or answers 409 when it changed in the meantime.
  - **Apply the deleted-user policy** is the other choice. Nothing is deleted on its own.

With the server stopped, copying `data/bookmarks` is a backup. While it runs, copy only `snapshots` and `archive`,
which are written whole.

## Diagnostics

The tab shows `GET /Bookmarks/Admin/Diagnostics` as text:

- the versions and the build's Jellyfin line;
- the bookmark file, its schema and status, and the copies kept next to it;
- the clip folder, clips waiting or being made, and files waiting to be deleted;
- clip file renames not finished (`ClipRenames`);
- the last missing-clip sweep (`ClipSweep`), with each clip folder left out and why, and the confirm button;
- the deleted-user policy and the unknown users;
- bookmarks per user (`BookmarkCounts`), counts only, with a warning once the file is over 3 MB (every change writes
  the whole file; that is quick up to about 5 MB);
- the web client problems reported since the start (in memory only, at most 200 rows).

The API body also has the kit's `Verifier`, `Detached`, `Maintenance`, `LibraryChanges` and `JellyfinEnhanced`, and
Bookmarks' `Identity`, `JeImport`, `ClipRoots`, `ClipStorage` and `Ffmpeg`.

## Where things are stored

Everything is under `<data dir>/data/bookmarks/`. `<data dir>` is `/var/lib/jellyfin` for the Debian package, `/config`
in the official Docker image, and `C:\ProgramData\Jellyfin\Server` for the Windows installer.

| Path | What |
| --- | --- |
| `bookmarks.json`, `.bak` | The data (schema 2), through the kit's JSON store, and its previous version. |
| `bookmarks.json.v1-<time>` | A schema 1 file, kept by the upgrade until you delete it. |
| `bookmarks.json.corrupt-<time>` | A file moved aside as unreadable (UTC). |
| `bookmarks.json.keep-snapshots`, `.last-restore` | The snapshots kept after a recovery; the snapshot restored last. |
| `snapshots/`, `snapshots/pre-op/` | Daily snapshots, and those taken before an operation. |
| `archive/bookmarks-archived.jsonl` | The archive. |
| `kit-users.json` | The kit's list of deleted or unknown users. |
| `clip-rename-<id>.json`, `renamed-clips.json` | A clip rename under way; the history of finished renames. |
| `clips/` | The default clip folder. |
| `userdata-demo.json`, `library-demo.json` | Developer demos only. |

Each clip folder holds a marker file, `.jfbm-clip-root`. The settings are in
`<data dir>/plugins/configurations/Jellyfin.Plugin.Bookmarks.xml`.

### The bookmark file

- **Schema 2** holds, per bookmark:
  - its name;
  - its video's identity (kind, title, year, provider ids, runtime, series and episode numbers, and path, which only
    admins' tools show);
  - `Origin` (`Native` or `JellyfinEnhanced`; `Adopted` is reserved and not written);
  - its attach, detach and deletion times;
  - per clip, a size estimate and "missing since".

  Per file, it holds `ClipRoots`, `ClipRootTokens`, the naming preferences, the Jellyfin Enhanced ledger
  (`ImportRuns`), `KnownUsers`, the move-journal position (`MoveJournalId`, `LastMoveSeq`) and `PendingFileDeletes`.
- A save is flushed, then atomically replaces the file. A failed save changes nothing (503). Unknown fields are kept.
- An unreadable file is moved aside and the `.bak` is used. If that fails too, the newest snapshot holding bookmarks is
  restored, and if there is none, the data is read-only. Bookmarks never starts empty on its own over a file that may
  hold bookmarks.

### Read-only data

| `StoreReadOnlyReason` | Cause | Listed |
| --- | --- | --- |
| `NewerVersion` | Written by a newer Bookmarks. | As far as readable; exportable. |
| `MigrationFailed` | The upgrade from schema 1 failed; the file is untouched. | Nothing; no export. |
| `DataMissing` | `bookmarks.json` and `.bak` are missing or empty, and no snapshot holding bookmarks can be restored. | Nothing. |
| `DataUnreadable` | `bookmarks.json` (or `.bak`) is unreadable, and nothing could take its place. | Nothing. |

While the data is read-only:

- Every change answers 503 with the store's sentence.
- Nothing writes on its own. The clip worker, the `.partial` clean-up, the identity service and the maintenance stay
  idle, and each is logged once by `Jellyfin.Plugin.Bookmarks.Storage.BackgroundWriteGate`.
- Downloads still work.

The capabilities carry `StoreReadOnly` and `StoreReadOnlyReason`. The settings page shows the sentence as a banner.

### Clips

- **Writing.** Before a job writes, its clip folder (without the user sub-folder) is recorded in `ClipRoots`.
  - A clip is written as `<name>.partial` and renamed when it is complete, never over a file.
  - Jobs survive a restart. They resume after startup and after the `.partial` clean-up.
- **Remakes** keep the old file until the new one is written.
  - If the name is still right, the remake is written beside the old file and then replaces it.
  - If the old file is in use or its name is taken, the new clip gets ` (2)`, and the old file goes once the bookmark
    points at the new one.
  - A failed remake leaves the old file.
- **Only clip files in the clip folders are touched**: `.mp4` or `.mkv` files strictly inside a recorded folder, with
  no link on the way, and their artwork files. Nothing else in a clip folder is ever written, deleted, moved or served.
  - A path that fails these checks can't be downloaded or deleted (404).
  - A folder that isn't there is never taken for files that are gone: deletes there are 503 and change nothing.
- **Files in use.** A delete removes the file first (three tries, 0.2 s apart), then the record. If the file is still
  in use, the answer is 409 and nothing changes. Files nobody waits for go to `PendingFileDeletes`, which is retried
  at start and daily.
- **Clip-only tombstones.** Deleting a bookmark without its clip keeps the record (`DeletedUtc`, name, note, and the
  clip reduced to its file) and stops a running job.
  - Bookmark routes answer 404 for it, but the file still downloads.
  - Deleting the clip (204) removes both the file and the record. My Clips lists tombstones.

#### Unfinished clip files

At each start, before jobs resume, the janitor deletes `.partial` files that a stopped server left behind.

- It looks in every recorded clip folder that is there, and one level below. It never goes through a link.
- It deletes only names Bookmarks gives a clip being written, last written before this start.
- A file in use waits. A missing folder is left alone.

It logs one line of counts (`Jellyfin.Plugin.Bookmarks.Clips.PartialFileJanitor`).

#### Clip artwork

`GiveClipsVideoArtwork` (`Clips/ClipArtwork`) is for a clip folder that is a Home Videos and Photos library.

- A clip `<clip>.mp4` gets `<clip>-poster.<ext>` (Primary) and `<clip>-fanart.<ext>` (Backdrop), from the video's
  Primary and first Backdrop. These are the names Jellyfin's `LocalImageProvider` takes for a video in a mixed folder.
- For an episode, the poster is the series' Primary (else the episode's). The episode's Primary becomes
  `<clip>-thumb.<ext>`, and the backdrop is the episode's (else the series').
- Images are copied to `<name>.<32 hex>.tmp` with the source's last write time, then moved over `<name>`. That is the
  only file ever replaced. If the clip is a library item, an image refresh is queued.

**The first frame** (`UseClipFirstFrameAsThumbnail`; `ClipFrameExtractor`, `FfmpegFrameCommandBuilder`):

- Jellyfin's ffmpeg takes the clip file's first video frame as a JPEG (60 s timeout). It is written as
  `<clip>-poster.jpg`, with the clip file's last write time, and copied to `<clip>-thumb.jpg`.
- A poster with that time is up to date, so nothing is extracted twice for the same file.
- On a failure, the plugin logs a Warning with the bookmark id (the path at Debug) and falls back to the video's
  images. HDR clips' frames aren't tone-mapped.

**When it runs:**

- after a clip is in place and recorded;
- after a rename (the artwork follows the new name);
- after a delete lets go of a file;
- daily, as the last maintenance step (`ClipArtwork`).

Each hook catches everything and logs a Warning with ids only. Artwork is deleted only when it is orphaned: a name
`ClipArtworkNames` reads, in a recognised clip folder, where neither `<clip>.mp4` nor `<clip>.mkv` is there and no
record names either. A folder that is offline or not recognised is left out whole.

#### Free space

- **Estimate.**
  - Fast: the video's bitrate times the length, plus 5 %.
  - Accurate: 3, 5, 10 or 25 Mbit/s for up to 576, 720 or 1080 lines or more (at most 1.2 times the source bitrate),
    plus audio, times the length, plus 10 %.

  The estimate is kept with the job (`EstimatedBytes`).
- **When a clip is asked for, and again at its start**, the folder's free space minus this estimate and the other
  waiting or running ones must leave `MinFreeSpaceMegabytes`. Otherwise the answer is 503 and nothing is queued.
- **While writing**, the guard checks every 5 s.
  - Below half the reserve, the job stops and its `.partial` is deleted.
  - A full disk fails the job with "The clip drive is full.". A full disk is ffmpeg's "No space left on device", its
    exit code (-28, or 228 on Linux), or a full-disk error when reserving or moving.
- **No folder, or a dead link**, means the folder is unavailable and clips are refused. **Unreadable free space**
  (access denied, or a share silent for 10 s) switches the guard off for that folder, with one Warning.

#### Playlist export files

`PlaylistExportService` runs one worker, started with the first export. It keeps the newest ten finished exports per
user, in memory only.

**What goes in.** `PlaylistExportPlanner` picks the entries in playlist order. An entry goes in when:

- the user may see and download the video;
- the video's own media source is a regular file that is there (not an ISO, a disc, a shortcut or a `.strm`);
- it has a video stream and a known length.

Every other entry is listed with its reason. An entry the user may not see is listed without its name.

- **Format.** The largest video's size fitted into 1920x1080 (or into `MaxVideoHeight` at 16:9). The frame rate is the
  one most of the running time has, snapped to a standard rate, at most 60.
- **Command** (`FfmpegJoinCommandBuilder`): one input per video, and a `filter_complex` read from a file in the temp
  folder (ffmpeg 7 and later). Each video is scaled, padded, tone-mapped as clips are and cut to its exact length. Its
  audio is resampled to 48 kHz. Then the parts are concatenated and encoded with libx264 and AAC at the clip settings.
- **Files.** An export goes through the same checks as a clip job: the free-space guard, the watchdog, the clip
  folder's checks and the name gate.
  - It is written as `<name> [00.00.00-hh.mm.ss] (<export id>).mp4.partial` and moved to `<playlist name>.mp4`.
  - With `GiveClipsVideoArtwork` on, the poster is copied as `<name>-poster.<ext>`.
- **Not a clip.** An export has no record, so the clip lists, the sweep, renames and pending deletes never see it.

#### Clip file renames

The file moves first and the data second.

- Just before the move, a note `clip-rename-<id>.json` is flushed to disk. The moved file is flushed before the data
  names it, and the note goes once the data does.
- A note left by a crash is finished from what is on disk: at the next start, daily, and before the next action on that
  clip. Until then nothing deletes, forgets or moves the clip (503), and the row says **Rename not finished**.
- The file is identified by its file id and volume (else by size and last write time).
- `renamed-clips.json` keeps the newest 2000 finished renames. A restored snapshot or an import that names a clip's old
  path is pointed at the renamed file again.

#### Missing clip files

The daily maintenance's `MissingClips` step marks a clip whose file is gone from its own clip folder
(`MissingSinceUtc`), and clears the mark when the file is back.

- **Its own clip folder** is proved by its marker, `.jfbm-clip-root`. It holds `RootId=` (12 hex characters of the
  SHA-256 of the folder's path) and `Token=` (32 random hex digits, recorded in `ClipRootTokens`).
  - The worker writes the marker with a folder's first clip.
  - A folder without a marker gets one from the first run that finds its clips there and none gone.
  - A marker with another token, or none while one is recorded, belongs to another folder.
- **Folders left out whole** (nothing marked; Diagnostics' `UnavailableFolders`):
  - `NotThere`;
  - `NoMarker`: none of its clips are there;
  - `Unproven`: some are there, some gone;
  - `MarkerNotWritten`;
  - `AllMissing`: every clip gone at once.
- **Gone for good.** An admin presses **This is the clip folder; its clips are gone**
  (`POST /Bookmarks/Admin/ClipFolders/{rootId}/Confirm`). After a dry run and a snapshot, the folder gets a new marker
  and its clips without a file are marked missing.
- **Retention.** After `MissingClipRetentionDays`, a deleted bookmark's kept clip moves into the archive
  (`ClipMissing`), and a live bookmark's clip entry is forgotten.
- The sweep never deletes, moves or renames a clip file.
- **A clip folder that is away is never made again** by a clip job, since that would make every clip in it look
  deleted. The job fails with a sentence naming the remedy.

### Snapshots

These are the kit's snapshots (see [kit/README.md](../../kit/README.md)): daily ones (`SnapshotsToKeep`), and up to 5
per operation in `pre-op/`. None are taken while the data is read-only.

- **At start**, if `bookmarks.json` is missing, empty or unreadable and there is no usable `.bak`, the newest snapshot
  that holds bookmarks is restored (`RestoredFromSnapshot`, with a banner and a Warning). Its clip jobs are marked
  failed.
- **Kept snapshots.** After a recovery or an empty start, `bookmarks.json.keep-snapshots` names the snapshots there
  were. They are kept until one is restored. Rotation never deletes a snapshot dated more than a day ahead.

### Archive and kit-users.json

- **`archive/bookmarks-archived.jsonl`** is append-only and included in exports. It holds:
  - bookmarks of videos gone longer than `DetachedRetentionDays` (moved back when the video returns);
  - kept clips gone longer than `MissingClipRetentionDays` (`ClipMissing`; these never come back).

  Only *Purge* deletes from it, after a copy.
- **`kit-users.json`** lists the users whose data is kept after they were deleted or found unknown. It is never started
  empty on its own. While it can't be read, a banner shows, and *Remap by name* and imports by name answer 409.

### Missing and moved videos

Jellyfin gives a moved or renamed file a new id. Each bookmark keeps its video's identity, and
`Services/BookmarkIdentityService` (on the kit's item identity and record lifecycle) keeps it current.

- **A video removed** (by a scan, a real-time change, or the kit's verify sweep) turns its bookmarks into **"Not in
  library"** (`Detached`), keeping everything.
- **Found again**, the bookmark is reattached in one of two ways:
  - **exactly**: the same id, a journal move or the same path;
  - **by provider ids**: only when the video is the only candidate and its runtime is within 2 % and at most 60 s.
    The bookmark is then marked **"Relinked, check position"** until its next edit.
- **Library Maintenance's move journal** (`<data dir>/data/librarymaintenance/moves.jsonl`) is read at start, and when
  Library Maintenance calls `Jellyfin.Plugin.Bookmarks.Integration.ItemMovedHookV1.OnItemsMoved`.
- None of this changes `UpdatedAt`, names, notes, positions or clips.

### Deleted users

- Only an explicit deletion changes data: Jellyfin deleting a user, or *Apply deleted-user policy*. A snapshot is taken
  first.
- The daily maintenance only compares: unknown user ids are listed, never deleted.

### For other plugins

`Jellyfin.Plugin.Bookmarks.Integration` has two public static classes that use only BCL types. Other plugins find them
through `AssemblyLoadContext.All`, by the assembly name `Jellyfin.Plugin.Bookmarks`, and call them by reflection.
Neither throws into its caller or blocks it.

- `ItemMovedHookV1.OnItemsMoved(string)` is Library Maintenance's move hook.
- `ClipRootsV1.Get()` returns a `string[]` of every folder Bookmarks writes clips to: absolute paths, without a
  trailing separator. **An empty array means "not answering"**, never "no folders".

## REST API

- **Who.** The user routes need a signed-in user and refuse API keys with 403. `Admin` routes need Jellyfin's admin
  check, which an API key passes.
- **Format.** Times are in ticks (10,000,000 per second). Errors are problem details. Null fields are left out.
- **Read-only data.** Every change answers 503 before any lookup.
- **Concurrency.** `UpdatedAt` moves on with every user change. `IfUpdatedAt` makes a stale update or rename a 409.
- **Schemas** all start with `Bookmark` (`Api/ApiConventionTests`). The wire format is pinned by
  `Api/WireFormatTests`.
- **Strict queries.** An unknown sort, an unknown enum name, a limit outside 1 to 200, a negative start or a search
  over 100 characters is a 400.

### Bookmarks

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/Bookmarks?itemId=` | Your bookmarks. |
| GET | `/Bookmarks/Query` | 50 a page; filters and `sortBy` `UpdatedAt`, `CreatedAt`, `Name`, `ItemName`, `Position`. |
| GET | `/Bookmarks/Groups` | Grouped by video, 25 videos a page. |
| GET | `/Bookmarks/{id}` | One bookmark, with its clip status. |
| POST | `/Bookmarks` | `{ItemId, StartTicks, EndTicks?, Name?, Note?, MediaSourceId?, AudioStreamIndex?}`. |
| POST | `/Bookmarks/{id}` | **Replaces** every field: `{StartTicks, EndTicks?, Name?, Note?, IfUpdatedAt?}`. A body with neither `Name` nor `IfUpdatedAt` (Bookmarks 1.0's) keeps the name. |
| POST | `/Bookmarks/{id}/Name` | `{Name?, IfUpdatedAt?}`. |
| DELETE | `/Bookmarks/{id}?deleteClip=` | Keeps a clip file as a tombstone unless `true`. |
| POST | `/Bookmarks/BulkDelete` | `{Ids, DeleteClips}`. |
| GET, POST | `/Bookmarks/Preferences` | `{AskForName?, PauseWhileNaming}`. |
| POST | `/Bookmarks/{id}/Clip` | `{Mode?}`, answers 202. |
| POST | `/Bookmarks/{id}/Clip/Cancel` | An existing file stays. |
| DELETE | `/Bookmarks/{id}/Clip?onlyIfMissing=` | Deletes the file first. |
| GET | `/Bookmarks/{id}/Clip/File?download=` | The file, with the download permission. |
| GET | `/Bookmarks/Capabilities` | What the web client needs to know. |
| POST | `/Bookmarks/Diagnostics/ClientHealth` | A browser's missing-parts report. |
| GET | `/Bookmarks/ClientScript` | The web script (anonymous). |
| GET | `/Bookmarks/Pages/{key}` | A page shell (`bookmarks`, `clips`; the demo pages too in a build with the demos). |

### The clips

These routes cover the caller's own clips, tombstones included.

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/Bookmarks/Clips` | 50 a page; `sortBy` `Newest`, `Oldest`, `Name`, `ItemName`, `Size`, `Duration`. |
| GET | `/Bookmarks/Clips/Summary` | Counts and total size. |
| GET | `/Bookmarks/Clips/Status?ids=` | 1 to 200 ids. |
| GET | `/Bookmarks/Clips/Media?ids=` | 1 to 200 ids: the library item and artwork for the clip cards. |
| GET | `/Bookmarks/Clips/{id}/Artwork/{kind}` | `Thumb`, `Fanart` or `Poster`. |
| POST | `/Bookmarks/Clips/BulkDelete` | `{Ids}`. |
| POST | `/Bookmarks/Clips/{id}/Name` | `{Name, RenameFile, IfUpdatedAt}`. |
| POST | `/Bookmarks/Clips/{id}/RenameFile` | Renames the file to the clip's name. |

### Playlist exports

These routes need clips turned on and **Allow media downloading** (else 403). They cover only playlists the caller may
open (else 404), and only the caller's own exports.

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/Bookmarks/Playlists/{playlistId}/Export` | The estimate, with `CanExport` and `Problem`. |
| POST | `/Bookmarks/Playlists/{playlistId}/Export` | 202 with the export. |
| GET | `/Bookmarks/Exports` | The caller's exports since the server started. |
| GET | `/Bookmarks/Exports/{exportId}` | One export. |
| POST | `/Bookmarks/Exports/{exportId}/Cancel` | Stops it, and deletes its `.partial`. |

### Admin

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/Bookmarks/Admin/Diagnostics` | See "Diagnostics". |
| POST | `/Bookmarks/Admin/Import/JellyfinEnhanced?dryRun=` | A dry run unless `false`. |
| POST | `/Bookmarks/Admin/Users/Remap?by=Name&dryRun=&ifPlan=` | A dry run by default; its answer carries `PlanToken`. A real run with `ifPlan` writes only that plan (409 when it changed); a real run without it does what the remap finds then. |
| POST | `/Bookmarks/Admin/Users/ApplyPolicy` | `{UserIds}`. |
| POST | `/Bookmarks/Admin/Detached/Purge?olderThanDays=&includeArchive=` | The only hard delete of missing videos' bookmarks. |
| GET | `/Bookmarks/Admin/Export` | An attachment. |
| POST | `/Bookmarks/Admin/Import?mode=&dryRun=&mapUsersBy=` | `Merge` or `Replace`; `Id` or `Name`. |
| GET | `/Bookmarks/Admin/Snapshots` | |
| POST | `/Bookmarks/Admin/Snapshots/Restore?name=` | |
| POST | `/Bookmarks/Admin/Data/StartEmpty` | Only while the data is missing or unreadable. |
| POST | `/Bookmarks/Admin/Users/Marks/StartEmpty` | Only while `kit-users.json` is unreadable. |
| POST | `/Bookmarks/Admin/Maintenance/Run` | 202. |
| GET | `/Bookmarks/Admin/Shortcuts/Check?combo=` | |
| POST | `/Bookmarks/Admin/ClipFolder/Check` | `{Path}` gives `{Path, Valid, Warnings}` and changes nothing. |
| POST | `/Bookmarks/Admin/ClipFolders/{rootId}/Confirm?dryRun=` | A dry run by default. |
| GET | `/Bookmarks/Admin/Clips` | Every user's clips (no `Note`), with `AdminsCanManageAllClips` on. |
| GET | `/Bookmarks/Admin/Clips/Summary` | Per-user totals. |
| GET | `/Bookmarks/Admin/Clips/Status?ids=` | |
| GET | `/Bookmarks/Admin/Clips/{id}/File?download=` | Logged. |
| POST | `/Bookmarks/Admin/Clips/{id}/Cancel` | |
| DELETE | `/Bookmarks/Admin/Clips/{id}?onlyIfMissing=` | |
| POST | `/Bookmarks/Admin/Clips/BulkDelete` | |

A build with the demos also has `/Bookmarks/Admin/{IdentityDemo,LibraryDemo,LibraryChangeDemo,UserDataDemo}/...`. They
answer 403 unless the demo is turned on.

## Background work

- **Library changes.** The kit's monitor batches item events after startup. `Library/BookmarksPostScanTask` hands each
  scan's changes over as one full pass.
- **The clip worker** runs on the kit's background-service base. It starts after startup and restarts 30 s after a
  failure.
- **"Bookmarks: Maintenance"** (`Tasks/BookmarksMaintenanceTask`) runs daily at 03:10. In order, it does the snapshot,
  the kit's retention, user reconciliation, the verify sweep, re-resolution and reattach, waiting deletes and renames
  (`ClipFiles`), the missing-clip sweep and the clip artwork (`ClipArtwork`). The verify sweep also runs after each
  start.
- **Developer demos**, in a build with them, are off by default. Their sandbox probes turn them on and off. Never turn
  one on on a server in use.

## The sandbox

The sandbox scripts in `scripts/` run a Jellyfin of your own on 127.0.0.1, with its own folders under
`.sandbox\<name>`, test users and media. [scripts/README.md](../../scripts/README.md#bookmarks-checks) lists the
Bookmarks probes and webchecks, and which part of this file each one covers. The sandbox deploys a Debug build, so the
demos are there.

## Notes and limitations

- **Clips** are made from regular video files only (no disc folders, ISOs or remote streams). They take the video and
  the playing (or default) audio track, without subtitles. Download links carry the token in the query, as Jellyfin's
  own do.
- **Backups.** The export holds clip records, never clip files, and Jellyfin's backups hold neither. Back up the clip
  folder too. The default one is inside `data/bookmarks`.
- **Coupling to the web client.** The UI depends on jellyfin-web's structure, declared with fallbacks in
  `Web/anchors.json`.
  - A missing part switches off only its own feature.
  - It warns once per page load and is reported to the server.
  - `scripts/Test-WebAnchors.ps1` checks a web client before an update.
- **The script tag.** The kit's middleware adds
  `<script data-jfbm-plugin="<version>" src="../Bookmarks/ClientScript?v=<version>-<build id>" defer></script>` to
  `index.html` on every request.
  - `index.html` is then sent uncompressed with `Cache-Control: no-cache`; the file on disk never changes.
  - It coexists with Jellyfin Enhanced, JavaScript Injector and File Transformation-based plugins.
  - A failure serves the page unchanged, with one warning (`Jellyfin.Plugin.Bookmarks.Kit.WebInjection`).
- **The pages** live in jellyfin-web's "Page not found" view, so the experimental layout (no drawer) has no Library
  tools section. The routes still work from links.
- **Jellyfin Enhanced's Reviews, TV layout.** On the TV layout, Bookmarks takes Jellyfin Enhanced's closed Reviews
  section out of the focus order and adds a **Bookmarks** button that jumps to its own section. Where the D-pad still
  sticks, turn on Jellyfin Enhanced's **Expand reviews by default**, or turn its reviews off.
