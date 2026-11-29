# Tag Cloud

A Jellyfin plugin that draws the tags, genres, actors, directors, writers or studios of a server's movies and shows as
a word cloud, counted for each viewer over the titles they can see. This is its technical documentation; the user guide
is [README.md](README.md), the release notes are the `changelog` in
[build.12.yaml](build.12.yaml) and [build.yaml](build.yaml).

Two lines are built from the same source:

- **2.x** for Jellyfin **12.4** (`net10.0`, `-p:JellyfinTarget=12`, [build.12.yaml](build.12.yaml)): the line that is
  released, through the plugin repository.
- **1.x** for Jellyfin **10.11.5** (`net9.0`, the default build, [build.yaml](build.yaml)): it builds and its tests
  run, but it isn't released.

Not in either: export and import of the saved clouds.

**What it changes on a server**: one script tag added to the web client's `index.html` as the server sends it (nothing
is written to the web client's files, and the tag goes with the plugin or its switch), its settings file
`plugins/configurations/Jellyfin.Plugin.TagCloud.xml`, and its data folder `data/tagcloud` (the saved clouds and their
snapshots). The index lives in memory only. It reads the libraries and the server's database and writes to neither.

## Layout

| Folder | What it holds |
| --- | --- |
| `Index/` | The index: `TitleReader` (titles with their tags, genres and studios), `PeopleReader` (credits), `IndexState` and `TagCloudIndexSnapshot` (built, then immutable), `TagCloudIndex` (the current snapshot, patches and rebuild requests, with `IndexBuildReason` and `IndexStates`), `TagCloudIndexWorker` (the builds and their retries) and `TagCloudLibraryConsumer` (library changes). |
| `Services/` | `TagCloudQueryService` (counts for one user) over `VisibilityMasks` (which titles a user sees) and `PersonPictures` (the people clouds' photos); `TagCloudCloudService` (saved clouds); `TagCloudAdminService` (status, rebuild). |
| `Clouds/` | The saved clouds' store: `SavedCloudDocument` (schema 1), `SavedCloudRecord`, `CloudLook` (the look, normalised) and `SavedCloudOwner` (the kit's store and users-service owner). |
| `Api/` | The controllers and their DTOs. |
| `Library/`, `Tasks/` | The post-scan task that flushes library changes, and the daily maintenance. |
| `Web/` | The web client: `js/` (API, layout, packer, look, renderer, settings panel, page), `css/`, and `anchors.json` (empty: the page uses no jellyfin-web element but the kit's page host and nav link). |
| `Configuration/` | The settings, `SettingsChanges` (what a save changed, for the log) and the dashboard page. |

## How it counts

**The index.** Built in full once the server has started (the kit's startup gate), every day by "Tag Cloud:
Maintenance" (03:40 by default; its trigger is changed under Scheduled Tasks), after more than `FullRebuildAfterChanges`
changed titles in one batch of library changes (500 by default) or a removed folder, on an admin's **Count the library
again** (or **Recount** on the page), and when a source is turned on. A full build reads:

- the titles: one `GetItemList` of every movie and series without a user (server-wide work), whose tags, genres and
  studios are columns of their rows. On 12.4 the alternate versions merged into a movie are asked for too, so each
  version is a title of its own on both lines, as a patch reads it;
- the credits: one grouped, read-only read of `PeopleBaseItemMap` joined to `Peoples` through the server's
  `IDbContextFactory` (the same tables on both lines), or, when that can't run (no factory, a schema change, a lock),
  the library's `GetPeople(item)` for each title, slower but on the public API only. A title whose credits can't be
  read that way is counted without people; when more than a tenth of the titles fail (`PeopleReader.MaxFailedShare`),
  the build fails instead, so a server that can't read credits at all keeps the index it has. Status and Diagnostics
  say which path ran (`PeoplePath` `Database` or `PerItem`) and how long it took.

A failed build leaves the index there is in use. When there is none yet (the first build failed), the build is tried
again after 30 s, twice as long after each failure up to 30 minutes, or at once when a rebuild is asked for; meanwhile
the page's requests answer 503 with the code `IndexFailed`, and the page stops asking.

Between full builds the kit's library-change monitor batches Jellyfin's item events for movies, series, folders and
libraries (a 60 s quiet period) and the post-scan task flushes it inside every scan; each changed title is read again
with its credits and patched in. A changed folder or library adds nothing to the index but publishes a new generation
all the same (its tags decide who sees the titles under it). A patch that fails partway publishes what it applied, and
a new generation even when it applied nothing, before the kit logs the failure. A removed title keeps its ordinal as a
gap until the next full build: only a full build numbers the titles again.

**Words.** Keyed by their trimmed text in lower case ("Horror" and "horror" are one word), shown in the casing most of
their titles use; studios by name. TV counts series, never episodes. Actors, directors and writers are the people types
`Actor`, `Director` and `Writer`.

**Each request.** The caller's titles come from the kit's `LibraryAccess.CreateQuery` (`new InternalItemsQuery(user)`
with the libraries asked for, intersected with the user's) and core's `GetItemList`. On 10.11.5 that applies library
access, parental ratings and the blocked and allowed tags of the title and its series in SQL, then each item's own
`IsVisible(user)`, whose tag check adds the tags of the title's parents and its library (`GetInheritedTags`); on 12.4
the SQL filters are the whole check, and they test the tags of the title, its series, every folder above it and its
library path's folder. They are kept as a mask over the snapshot's ordinals, per user, the user's access (libraries,
parental limit, tags), scope and libraries, 64 masks at most:

- a mask is used only with the snapshot it was read for: every new generation (a patch, a patch that failed partway, a
  changed folder or library, a full build) reads each mask again in full at its next use;
- a mask is read again after five minutes whatever happens (`VisibilityMasks.MaxAge`), for what no event names, so a
  title a viewer may no longer open leaves their cloud within that time at most;
- a cloud over several libraries joins the masks of those libraries when the library picker has just read them, for
  the same generation and as old as the oldest of them;
- an admin's change to a user's access changes the mask's key, so it applies at the next request.

A cloud is the index's words counted over that mask, heaviest first; narrowing intersects the titles of each narrowing
word first. A narrowing word the caller's titles don't carry is ignored, so it can't tell a word of hidden titles from
an unknown one.

**Filtering a word's titles** runs on the server, over the index: each title's record holds what the list sorts and
filters by (sort name, original title folded for the name filter, premiere date, date added, community rating, a
movie's picture size), columns of its own row read at a full build and at every patch, so a filtered page costs no
library reads but its posters. Played state is the user's and changes with every play, so **Unwatched only** asks
`IUserDataManager` for the titles still in after the other filters (a movie's own played flag; a series'
`UserItemDataDto.Played`, core's folder rule) on the first page; the pages after it reuse that list (32 lists kept, per
index generation), so **Load more** neither asks again nor shifts the list.

## The web client

`Web/js` is built by the kit into one script (`GET /TagCloud/ClientScript`) that the `index.html` tag loads; the files
are concatenated in name order. The page `#/jftc-cloud` is registered with the kit's page host (its own route, or Plugin
Pages by `PageHostMode`) and linked from **Library tools**. What the cloud counts is in the hash (`source`, `scope`,
`libs`, `narrow`, `sel`, `cloud`); `show=1` opens the full-screen view, an overlay on `document.body` built by the same
page, so a link (`#/jftc-cloud?cloud=<id>&show=1`) opens a saved cloud full screen and a click in the page's own turn
lets the browser go full screen. Opening a link to a saved cloud replaces its history entry; a click on one adds one.

- `20-api.js`: the shared state and the API calls.
- `30-layout.js`: which words to show, their sizes, shades and order (pure; a stable FNV-1a hash orders equal weights).
- `32-titles.js`: the titles list's view (sort, direction, minimum resolution, Unwatched only; kept per user on the
  device as `jftc:titles:<user id>`), what it asks the server for, its count, and where the picture card goes (pure).
- `35-pack.js`: the packed layout, which fits each word against the shapes of the letters already placed, with size
  mixing.
- `38-look.js`, `50-settings.js`: the look's choices, defaults and ranges (`TC_LOOK_RANGES`; the server holds a saved
  look to the same in `CloudLook`, and `Web/LookParityTests` pins the two together) and the settings panel. The look is
  kept per device in `localStorage` (`jftc:look`).
- `40-cloud.js`: the renderer (Cloud as SVG, Rows as markup), click, hold (450 ms), right-click and keyboard. A
  finger's or a pen's long press is a hold only: its `contextmenu` never narrows, and the release's click is the hold's.
- `60-page-cloud.js`: the toolbar, saved clouds, the summary and narrowing chips, the titles card with its filters and
  its "Add to the filters" button (narrowing without a right-click: touch and TV), and the held word's cloud;
  `65-show-view.js`: the full-screen view.

What the page says when the server can't answer: while the index is being counted (503) it shows the server's progress
and asks again after 3 s, twice as long each time up to 30 s; when the count failed (503 `IndexFailed`), or any other
failure, it shows the error with **Retry**. Libraries or saved clouds that can't be read say so with **Retry**, never as
an empty list. **Recount** and the settings page's **Count the library again** read the status until the build they
asked for is over (the status's `BuildsFinished` passes the `BuildsStarted` the rebuild request returned, which is read
just before the request), then draw the new index or say that the count failed; a patch in between doesn't count.

**The picture card** (`40-cloud.js`, `tcPeek`): a mouse (`pointerType` `mouse`) resting 300 ms on a word with a
`peek(item)` shows a card on `document.body` beside the pointer, while the word's `<title>` (or Rows' `title`) is set
aside; leaving the word, scrolling, a press or a new layout puts it away. The people clouds' photos come from the
words' `PersonId` and `ImageTag` (looked up by name with `ILibraryManager.GetPerson`, cached per index generation), the
held word's titles' posters from their `ImageTag`, through the kit's `imageUrl`.

## Settings

Edited on the dashboard page (`configurationpage?name=TagCloud`): `EnableWebUi`, `EnableTagCloudPage`,
`ShowFallbackNav`, `PageHostMode` (`FallbackOnly`, `Auto`, `PluginPagesOnly`), `RegisterPluginPages`,
`ReportWebAnchorProblems`; the six sources (`EnableTags`, `EnableGenres`, `EnableStudios`, `EnableActors`,
`EnableDirectors`, `EnableWriters`; one turned off is neither offered nor indexed); `MaxWordsLimit` (100 to 2,000, steps
of 25; 1,000 by default), `TvMaxWordsDefault` (150), `AllowSharedClouds` (on); `FullRebuildAfterChanges` (500) and
`SnapshotsToKeep` (7). Each save is logged with what it changed; turning on a source the index doesn't hold rebuilds it.

The page also shows the index's status with **Count the library again**, the saved clouds' store when it can't be used
(its own message, which says what happened and what to do), and the admin Diagnostics. A request that fails says why (the
server's own message, its status, or that it could not be reached); an error in the page's own script says so instead,
with what had already happened (the settings were read, the settings were saved, the count was asked for). When the
page is shown again before a load of the settings answers, only the latest load's outcome is shown.

## Saved clouds

`data/tagcloud/clouds.json` (schema 1) through the kit's JSON store: a backup copy, a newer schema refused rather than
overwritten, daily snapshots in `snapshots/` and one before each of the kit's operations. A cloud keeps its name (at
most 80 characters, unique per owner), sharing, what it counts and its look, never counts. A user keeps at most 200.
Saves carry `IfUpdatedUtc`, so a save over a newer one is 409; fields a newer version wrote, in the cloud and its look,
are kept. When a user is deleted (the kit's users service, `DeletedUserPolicy.KeepAsOrphan`), their private clouds go
and their shared ones stay as "Former user" until an admin deletes them.

Two things sharing doesn't hide: a shared cloud shows every viewer its narrowing words (in its tooltip and chips), also
words of titles that viewer can't see (the counts are always the viewer's own); and while sharing is turned off, shared
clouds, "Former user" ones included, are listed to nobody, administrators too, so they can be deleted from the page only
once sharing is on again.

**When the saved clouds can't be read.** If `clouds.json` (or its backup beside a missing file) can't be read and no
backup or snapshot can take its place, the store leaves the files as they are and serves nothing, read-only. Listing or
opening a cloud then answers 503 (an administrator is told the plugin's settings page says what to do; anyone else to ask
the administrator), so nobody takes their clouds for deleted, and the settings page shows the store's message. The
plugin has no recovery page: the way out is to stop the server, put a readable copy of `clouds.json` back (a snapshot
from `snapshots/` will do), or move what couldn't be read aside to start empty, and start the server again. A file
written by a newer version is shown but can't be changed.

## API

Every route but `ClientScript` needs a signed-in user; API keys get no clouds (there is no user to count for). While
`EnableTagCloudPage` is off, `Libraries`, `Words`, `Titles` and every `Clouds` route answer 403 `feature-disabled`
("The Tag Cloud is turned off by your server admin."); `Capabilities`, `Pages`, `ClientHealth` and the admin routes
still answer. `Libraries`, `Words` and `Titles` answer 503 until the first build is done (with the code `IndexFailed`
when it failed).

| Method | Route | Answer |
| --- | --- | --- |
| GET | `/TagCloud/Capabilities` | The sources turned on, the words slider's range, the TV layout's starting count, whether sharing is allowed, `IsAdmin`. |
| GET | `/TagCloud/Libraries?scope=` | The caller's libraries holding titles in the scope, by name, with their title counts. |
| GET | `/TagCloud/Words?source=&scope=&libraryIds=&narrow=&limit=` | The words, heaviest first, with the totals. `narrow` repeated, at most 10; `limit` 25 to `MaxWordsLimit`. A word of Actors, Directors or Writers carries `PersonId` and `ImageTag` (the person's photo) when the library has that person. 403 `feature-disabled` for a source turned off; 503 while a source just turned on is counted. |
| GET | `/TagCloud/Titles?source=&key=&scope=&libraryIds=&narrow=&order=&seed=&startIndex=&limit=&sort=&descending=&q=&minResolution=&unwatched=` | A page of one word's titles, filtered and sorted before the page is cut: `order` `Name` (A to Z) or `Random` (fixed by `seed`), or `sort` `Name`, `ReleaseDate`, `DateAdded`, `Rating` (`descending=true` the other way; a title without the value last both ways); `q` in the name or original title, ignoring case and accents (at most 100 characters); `minResolution` `Any`, `P480`, `P720`, `P1080`, `P4K` (movies only; a movie of unknown size is left out); `unwatched=true` (the caller's played state; a series is watched once fully played). `Total` counts what the filters keep, `Unfiltered` all of the word's titles. `startIndex` 0 or more, `limit` 1 to 200; anything else, or a `sort` with `order=Random`, is 400. A word the caller's titles don't carry gives an empty page. |
| GET, POST | `/TagCloud/Clouds` | The caller's clouds, then the shared ones by name; a new cloud (400 name or limits, 403 a shared one while sharing is off, 409 name taken). 503 while the store can't be read. |
| GET, PUT, DELETE | `/TagCloud/Clouds/{id}` | One cloud (404 if the caller may not open it); a save (403 another's, or turning sharing on while it is off: a cloud already shared may be saved as it is or stop being shared; 409 newer or name taken); a delete (the owner's, or an admin's of a shared one). |
| POST | `/TagCloud/Clouds/{id}/Duplicate` | A private copy, "… (copy)". |
| GET | `/TagCloud/Pages/{key}` | The page's shell for Plugin Pages' host. |
| POST | `/TagCloud/Diagnostics/ClientHealth` | The kit's anchor report; 204, 403 for an API key, 413 over 16 KB. |
| GET | `/TagCloud/ClientScript` | Anonymous: the web client's script, ETag the build's (304 when current). |
| GET | `/TagCloud/Admin/Diagnostics`, `/TagCloud/Admin/Status` | Administrators: the kit's Diagnostics with the store and the index; the index's state (`NotBuilt`, `Building`, `Ready`, `Failed`), progress, titles, words per source, generation, `PeoplePath`, build times and last error. |
| POST | `/TagCloud/Admin/Rebuild` | Administrators: asks for a full build in the background; poll Status until its `Generation` is higher, or its `State` is `Failed`. |

The admin Status and Diagnostics totals are server-wide, also for an administrator whose account can't open every
library (the README says so).

## Logging

Each class logs under its full name, so the whole plugin is `Jellyfin.Plugin.TagCloud` and the saved clouds' store is
`Jellyfin.Plugin.TagCloud.Kit.Storage`. For Debug detail, add an override to the server's `logging.json` and restart:

```json
{ "Serilog": { "MinimumLevel": { "Override": { "Jellyfin.Plugin.TagCloud": "Debug" } } } }
```

| Level | What |
| --- | --- |
| Information | A full build: why it ran (`Startup`, `Retry`, `LibraryChanges`, `RemovedFolder`, `Admin`, `Maintenance`, `SourceTurnedOn`), titles, words, the time of each phase and the people path. Why library changes asked for a full build. An admin's rebuild, with the admin's id (or "an API key"). Each settings save with what changed. An admin deleting another user's shared cloud. |
| Warning | The people read falling back to one read per title (the first time after a start; Debug after), titles whose credits couldn't be read (a build where more than a tenth fail fails instead), played state that couldn't be read (the first time; Debug after). |
| Error | A failed build, once, with the phase it failed in and what happens next. The store's own errors (a file that can't be read, a failed migration). |
| Debug | Each patch (and one that stopped partway), rebuild requests, each mask read or joined, saved-cloud changes, a deleted user's clouds, a missing photo or poster. |

## Building and testing

From the repository root, one `dotnet` command at a time:

```powershell
dotnet build plugins/TagCloud/Jellyfin.Plugin.TagCloud -c Release
dotnet build plugins/TagCloud/Jellyfin.Plugin.TagCloud -c Release -p:JellyfinTarget=12
dotnet test plugins/TagCloud/tests/Jellyfin.Plugin.TagCloud.Tests -c Release
dotnet test plugins/TagCloud/tests/Jellyfin.Plugin.TagCloud.Tests -c Release -p:JellyfinTarget=12
```

The first of each pair is the 10.11.5 line, the second the 12.4 line. Warnings are errors.

| Area | Tests |
| --- | --- |
| Kit conventions | `Api/ApiConventionTests` (schema prefix, controller names and routes, the one anonymous action), `Api/PublicBoundaryTests`, `Storage/SavedCloudStoreConformanceTests` (the kit's store suite). |
| The index | `Index/IndexTests`: what it holds, keys and casing, a full build, a patch, and the library consumer's threshold, removed-folder and changed-folder rules. `Index/PeopleReaderTests`: the database read on core's own model over SQLite, the same credits as the read per title, the fallback's logging, and a fallback where most titles fail failing the build. `Index/WorkerTests`: a failed first build, its retry and what the page is told; a failed rebuild. `Index/SettingsChangesTests`. |
| Counts | `Services/QueryServiceTests`: only the user's titles and libraries, narrowing, a word's titles. `Services/VisibilityMaskTests`: the kept masks and lists against a fresh service, after patches (one that names a title the change doesn't, one that fails on its first title or partway), builds and the maximum age, with fewer reads. `Services/TitleFilterTests`: each sort both ways, the name filter with accents, the minimum resolution, unwatched per user, paging with filters, visibility, refused values, and the people words' photos. `Api/TitlesApiTests`: the same on the wire, with the 400s. |
| Saved clouds | `Services/CloudServiceTests`: owners, sharing, names, conflicts, deletes and their logging, a deleted user's clouds, a store that can't be read. |
| The web client | `Web/ClientScriptTests` (the built script, embedded files) and `Web/tagcloud.test.mjs` (layout, packer, look, the cloud page and the settings page in the kit's fake page), which it runs with node; `Web/LookParityTests`; `Web/SettingsTests` (every setting on the page, the dashboard module). |

The node tests can also run on their own with the built script:
`KIT_CLIENT_SCRIPT=<file> KIT_PREFIX=jftc node --test plugins/TagCloud/tests/Jellyfin.Plugin.TagCloud.Tests/Web/tagcloud.test.mjs`.

In a sandbox ([scripts/README.md](../../scripts/README.md#tag-cloud-checks), "Tag Cloud checks"),
`scripts/tagcloud-probe.mjs` seeds the sandbox and checks every count against core's own `/Users/{id}/Items` for three
users, the people path, a patch, and the saved clouds' rules; `tagcloud-page.json` checks the page in a browser.

## Large libraries

What is cheap by design: a request reads the user's titles once per mask, generation and five minutes, and a filtered
page reads only its posters. Not measured yet, and worth measuring on a library of 10,000 movies or more:

- the first build's time and each phase (the Information line of the build gives them), with the database people read
  and with the fallback;
- the memory of the index and of 64 masks (one `bool` per title each), and of 32 kept "unwatched only" lists;
- the first cloud of a user (one `GetItemList` of their titles) against the next ones, and the time of `Words` with
  1,000 or 2,000 words;
- a library scan that patches many titles one batch at a time, against `FullRebuildAfterChanges`;
- the cloud and the full-screen view on a real TV.
