# Track Names

A Jellyfin plugin that gives audio tracks real names, such as the commentary tracks a file calls "ENG - DOLBY". This is
its technical documentation; the user guide is [README.md](README.md), the release notes are the `changelog` in
[build.12.yaml](build.12.yaml).

**Built for Jellyfin 12 only**: `net10.0`, `-p:JellyfinTarget=12`, [build.12.yaml](build.12.yaml), and no `build.yaml`.
A 10.11 build of the solution skips both of its projects (`kit/build/SkipLine.targets`, the root
[DEVELOPMENT.md](../../DEVELOPMENT.md#two-jellyfin-lines)), and the scripts refuse it on a 10.11 server. Its one line
starts at 1.x: version **1.0.0** (release tag `tracknames/v1.0.0`); development builds after it are 1.0.0.`<n>`,
numbered above the release. It was called Track Rename while in development (0.12.x, never released); 0.12.18 took the
name Track Names and kept the GUID `9eccd8e1-3e90-4015-a66f-304b04fa1285`.

- **In 1.0.0:** the candidate scan (the scheduled task, the Candidates tab, dismissals);
  names kept in Jellyfin through every way Jellyfin reads a file again; the rename dialog on an item's menu; names
  written into MKV files with MKVToolNix and into MP4 and M4V files with Jellyfin's ffmpeg, one file job at a time,
  checked and put back on any failure, and finished or put back at the next start; the History with Undo; the
  Settings tab and the diagnostics.
- **Not in 1.0.0:** the AI research (the research client, the Review tab's queue, auto-apply), planned for 1.1.
  Its settings are already on the Settings tab (kept, checked, the key write-only) and the Review tab says what it will
  hold; nothing reads them. **Linux is not verified**: the code has its paths (`/usr/bin`, `/usr/local/bin`, Jellyfin's
  ffmpeg), the UTF-8 locale for MKVToolNix, an MP4 copy's owner and permissions and network mounts (`Mounts`), and its
  tests run in CI's Linux job (1.0.1 fixed the ones that assumed Windows), but it hasn't run on a Linux server with real
  files yet. CI's Docker check loads it on Jellyfin 12.4 on Linux.

It writes to a media file only when an administrator asks for a name **Also in the file** (or undoes such a write).

**What it changes on a server**: its settings file `plugins/configurations/Jellyfin.Plugin.TrackNames.xml`; its data
folder `data/tracknames` (`candidates.json`, `dismissed.json`, `overrides.json`, `history.json` and the kit stores' `.bak` and
snapshots, and `jobs/<id>/` for each file job: `job.json` and, while a write runs, its backup `head.bin` and `tail.bin`);
an MKV file's track names and commentary flags, and an MP4 or M4V file (a checked copy with the new names swapped in under
its name, its `<stem>.tntmp-<job>.mp4` copy and `<stem>.mp4.tnbak-<job>` backup beside it while the write runs), when
asked; the titles of renamed audio tracks in Jellyfin's database (the stream rows, never the file); and the triggers
of its scheduled task **Track Names: Find unnamed commentary tracks**, which it keeps to the `CandidateScanSchedule`
setting. Its other task, **Track Names: Re-apply track names**, keeps Jellyfin's own triggers. While `EnableWebUi`
is on, the kit's middleware adds the ClientScript's tag to `index.html` as it is served (never on disk).

## Layout

| Folder | What it holds |
| --- | --- |
| `Api/` | `TrackNamesController` (the anonymous `AdminScript` and `ClientScript`), `TrackNamesAdminController` (administrators: `Diagnostics`, `Settings`), `TrackNamesDiagnosticsController` (signed-in users: the web client's `ClientHealth`), `TrackNamesCandidatesController` (administrators: `Candidates`), `TrackNamesItemsController` (administrators: an item's `Tracks`, and the item menu's `Menu`), `TrackNamesHistoryController` (administrators: `History` and its Undo), `TrackNamesJobsController` (administrators: the file jobs) and `Models/` (the DTOs). |
| `Overrides/` | Names kept in Jellyfin: `overrides.json` (`OverrideStore` and its records), the rules for a file read again (`OverrideRules`), the decorator of Jellyfin's stream repository and its registration (`MediaStreamRepositoryDecorator`, `StreamRepositoryDecoration`, `DecoratorStatus`, `StreamRows`), the applier (`OverrideApplier`, `ItemLocks`), the safety nets (`OverrideWiring`, `ReapplyNamesTask`), the name checks (`TrackNameRules`) and the API's service (`ITrackNamesTrackNames`, `TrackNamesService`, with the item menu's `EligibilityCodes`). |
| `Candidates/` | The candidate scan: the name rules (`TrackNameWords`), the scoring (`CandidateScorer`, `CandidateReasons`), the flag probe (`DispositionProbe`, `ProbeRunner`), the library read (`CandidateLibrary`), the scan (`CandidateFinder`), its task and schedule (`FindCandidatesTask`, `CandidateScanSchedule`, `CandidateScheduleKeeper`), `candidates.json` (`CandidateStore` and its records) and the API's service (`CandidatesService`). |
| `History/` | The audit log: `history.json` (`AuditLog`, `HistoryDocument`, `HistoryEntry` and its kinds, sources and targets), the item and version names (`VersionNames`), Undo's checks (`UndoRefusals`) and the API's service (`ITrackNamesHistory`, `HistoryService`). |
| `Files/` | What writing a name into the file could do, read only (`FileWriteCheck`): the container (`FileContainers`), MKVToolNix (`MkvToolNixLocator`, `MkvToolNixInfo`), the path checks (`WritePaths`, after Library Maintenance's), playback (`PlaybackUse`) and the reasons (`FileRefusals`); Jellyfin's library watcher held off a file while it is written (`WatcherScopes`); and the saves that reach the disk before they answer (`DurableFiles`). |
| `Files/Mkv/` | The MKV writer's parts: the programs (`MkvTools`: mkvmerge `-J`, mkvpropedit, ffprobe), mkvmerge's answer (`MkvTrackList`, `MkvTrack`) and ffprobe's (`ProbedStreams`, `ProbedStream`), the match of the file's tracks with Jellyfin's (`MkvTrackMatch`), mkvpropedit's arguments (`MkvEdit`, `FlagChange`), and the byte backup (`MkvLayout`, `MkvBackup`, `MkvBackupInfo`). |
| `Jobs/` | The file jobs: `jobs/<id>/job.json` (`FileJobStore`, `FileJob`, `FileJobTrack`, `FileJobState`, `FileJobOutcomes`), the one worker (`FileJobRunner`) and its start and recovery (`FileJobWiring`), the history and kept-name records of a write (`FileWriteRecorder`), Jellyfin's records of the item updated after a write (`IItemUpdater`, `ItemUpdater`) and the API's service (`ITrackNamesFileJobs`, `FileJobsService`). |
| `Storage/` | `StoreQueue`: a kit store's queue of changes, every change waiting written in one write (`overrides.json`, `history.json`). |
| `Tracks/` | Reading a video's audio tracks (`TrackReader`, `ItemTracks`, `AudioTrack`) and telling the same track and the same file again (`TrackFingerprint`, `FileIdentity`, `IFileTitleSource`). |
| `Configuration/` | `PluginConfiguration` (the settings), `IPluginConfigurationProvider` and its implementation, and the Dashboard page: `configPage.html` and the `TrackNamesJs.js` stub. |
| `Settings/` | `ITrackNamesSettings` and `SettingsService`: reading and changing the settings, and the Diagnostics entry. |
| `Web/admin/` | The Dashboard page's AdminScript module: `js/` (`10-common`, `15-texts`, `20-api`, `30-later`, `40-candidates`, `50-history`, `70-settings`, `90-mount`) and `css/`. |
| `Web/js/`, `Web/css/` | The ClientScript (the item menu's entry and the rename dialog, below): `10-selectors`, `20-api`, `30-texts`, `40-menu`, `50-dialog`, `55-dialog-save`, `90-main`, and `tracknames.css`. |
| `Web/anchors.json` | The one jellyfin-web element of its own the ClientScript uses: `renameIcon`, the entry's glyph. The item menu itself is the kit's. |

## The Dashboard page

`configPage.html` is only the skeleton (a loading note and `TrackNamesRoot`), with `data-controller` pointing at the
`TrackNamesJs` stub, which imports `GET /TrackNames/AdminScript` (the kit's AdminScript: `kit.js` and `Web/admin`) and
calls `mount(view, params)`. The page is in the Dashboard's menu (`EnableInMainMenu`).

The tabs are **Candidates**, **Review**, **History** and **Settings**, as WAI-ARIA tabs (the arrow keys, Home and End on
a keyboard; the D-pad moves the focus on the TV layout). `#/configurationpage?name=TrackNames&tab=settings` opens a tab
first. Review says what it will hold and that it comes later, and takes the focus itself so the D-pad reaches it. The
settings load at once; Candidates and History load when first shown, and are read again each time they are shown
again (the other tabs change them: a rename or a dismissal shows in History, an Undo there in Candidates' Dismissed
count, a settings save in the schedule's words), at the same page, with the selected rows that are still there. A view
jellyfin-web kept loads the settings again when shown, unless the form has changes, and the lists already loaded.

"Who" (History, Dismissed) is a user's name from `GET /Users`, read once for each opening of the page
(`trUserDirectory`, one per mount), again when a tab is shown again, and once more when a list names an id it doesn't
have (a user added since); an id still unknown then is a deleted user, "A former user", and isn't asked about again.

Every text of the tabs is in `15-texts.js` (`kit.addStrings`; `kit.t`/`kit.tNodes`), and every value from the server is
written as text (`kit.h`, never `innerHTML`); names from the library are in `<bdi dir="auto">`, and in a label, a
question or a toast `kit.text.isolate`d. A server sentence is shown isolated, a status code never.

**Candidates** (`40-candidates.js`): `GET …/Candidates`, 50 a page, in the API's order (the score, then the newest
item). Each row: a checkbox, the title (an episode's series and `S1:E2`; the year after a movie's title unless the name
ends with it already; for one version of several its file's name), each listed track (what it shows now, its language,
codec, channels, bit rate and score, and its reasons from `cand.reason.<Code>`, the server's sentence for a code the page
doesn't know, and the kind it looks like), the score, and the actions. **Rename…** calls the ClientScript's
`window.__jfkit.jftn.openRenameDialog(itemId, { trigger, onClose })` (below), and the list is read again when the dialog
closes; without that hook (`EnableWebUi` off, or a page loaded before the plugin) or on the TV layout the row has
**Open** (`kit.itemHref`, the item's page) and the tab says why, with Open Settings when the setting is off. The page
never loads the ClientScript itself: `EnableWebUi` off means no script. **Not a commentary** posts at once (no
question), with Undo (`DELETE …/Dismiss`) in its toast; the focus goes to the same place in the next row, and after the
toast's Undo (the item comes back with the next check) to where the row was. Selected rows (or **Select all on this
page**; a selection never crosses a page) are dismissed together after `kit.confirm` (`POST …/Candidates/Dismiss`; the
button stays off until the answer, and the toast counts the items marked now, not one `AlreadyDismissed`, and the
`NotFound` ones). **Run the check now** finds the task by its key
`TrackNamesFindCandidates` in `GET /ScheduledTasks`, starts it with `POST /ScheduledTasks/Running/{id}`, and reads
`GET /ScheduledTasks/{id}` every 2 s while it isn't `Idle` (stopping when the view is gone), with its percentage; the
list is read again when it ends. A check already running when the page opens is followed the same way, and so is one
started elsewhere later, once a list read says `ScanRunning`. A poll that fails for good (404, 401, 403) stops following:
a notice says so, Run is on again, and the list is read; a passing failure (a network error, a 5xx) is tried again in
2 s. Beside the
button: the last check (`LastScan`: when, the files read, the items found), and a failed or stopped check's notice.
The empty list says whether the library was ever checked and when the next check runs (`CandidateScanSchedule`).
**Dismissed (n)** shows `GET …/Candidates/Dismissed`, 50 a page, with who and when and Undo; **Back to the candidates**
reads the list again. A page that empties (the last one, after a dismissal or an undo) shows the last page there is, or
the first.

**History** (`50-history.js`): `GET …/History`, 50 a page, newest first, of one item after **Only this item** (a chip
shows all again). The columns: when, who (the user's name, "A former user" for a deleted one, "Track
Names" for its own entries and "An API key" otherwise), the item (and its version), the track, the change (old → new
for a rename, a reset and a name set aside; a sentence for the others; "An undo." for an undo's entry), where, the
source, and Undo for an `Undoable` entry not `UndoneBy` (else "Undone"). Undo posts `…/History/{id}/Undo`: done, a
toast and the page again (the undo's own entry first), with the focus on the undone entry's row (each row is
focusable with `tabindex=-1`; never an Undo, which the next Enter would press); a 409 shows the server's sentence next
to the row (`role=alert`) and changes nothing; a 404 says the entry is gone and reads the page again.

Empty and error states: a loading note; an empty list in words; a list that can't be read (a store the server
can't read is a 503) with the server's sentence and Try again; the scan task missing or unreadable, with Try again; a
check refused to start.

## The rename dialog (the ClientScript)

The kit's `EmbeddedScript` concatenates `kit.js` and `Web/js/*.js` in name order (with `Web/css` and `anchors.json`)
into one script, `GET /TrackNames/ClientScript` (anonymous, the MVID as its ETag). The kit's index.html middleware
(`AddIndexHtmlInjection`) adds its tag while `EnableWebUi` is on; no File Transformation is needed.

**The entry** (`40-menu.js`) is `kit.actionSheet.addItem`: **Rename audio tracks…** right after Refresh metadata, on
the item menu of an administrator only (the kit checks the sheet's admin-only commands and the user), on cards, list
rows, a right-click and the details page's More. `when(ctx)` decides from what is known, synchronously:

- never the TV layout (as Library Maintenance's Move: typing names with a remote is for another screen), never the
  bulk menu, one item at a time;
- `EnableContextMenu` and the `NamePattern`, from `GET /TrackNames/Items/Menu` without ids, asked when the user is
  known and on a viewshow at most once a minute; until the answer the entry is off;
- on cards and rows: a `Movie`, `Episode`, `MusicVideo` or `Video` that isn't a folder (`data-type`, `data-isfolder`);
- the item's answer when known: `GET /TrackNames/Items/Menu?ids=` (batched 50 ms, 100 ids at most, kept 5 minutes);
  an item asked about for the first time keeps the entry, and the dialog answers. On the details page, where the kit
  knows no type, the page's item is asked about on viewshow, and before the answer a sheet with "Media info" decides.

`10-selectors.js` checks the details page's More button (`kit.detailsMoreButton`) on each viewshow and the entry's
glyph once a page load; a miss is reported to `POST /TrackNames/Diagnostics/ClientHealth` while
`ReportWebAnchorProblems` is on.

**The dialog** (`50-dialog.js`, `55-dialog-save.js`) is a `kit.nativeDialog` (jellyfin-web's dialogHelper, so Back
closes it) with `trapFocus`: Tab stays inside, Escape closes it on every layout, and the focus goes back to what opened
the menu. Its size is dialogHelper's default, `small`, as Library Maintenance's Move (60% by 80% of a window of at least
80em by 45em, the whole window below that; jellyfin-web 12.4 has no rule for `medium`, with which the dialog grew past
the window and Save went off-screen); `max-height: 100%` holds it inside the window whatever the size rules, the header
and the footer (Save, Cancel/Back, the status) are its own rows, and only the tracks between them scroll. While a save
runs nothing closes it (`canClose`, Back and Cancel wait); the browser's Back can't be refused, so a save that ends after
the dialog closed says how it went in a toast. It loads `GET /TrackNames/Items/{id}/Tracks`, jellyfin-web's own `GET /Items/{id}` (each stream's
`DisplayTitle`, matched by `StreamIndex`: what every client shows now; without it the dialog builds that line with the
same rule) and the menu settings. One row per audio track in the file: its number, what it shows now, language, codec
and channels, the file's own name under a kept one ("In the file: …"), a name box (the kept name in it), **Commentary**
(`NamePattern` with `{people}`; no people are known yet, so `{people}` and the joining word before it go, and
"Commentary" when nothing is left), a kind (none, commentary, audio description, isolated score) and **Reset** for a
kept name. A stale name is shown set aside, with its reason (`StaleReason`, `StaleDetail`, set off with
`kit.text.isolate` as every server sentence that may quote a title) and **Use this name again**; a kept track the file
no longer has can only be reset. An empty box is no change. A box holding the file's own name (trimmed as the server
trims, `char.IsWhiteSpace`, and compared ordinally, as `OverrideApplier` does) keeps no name on the server, so its kind
choice is disabled and the row says so: over a kept name that is a reset, where none is kept it is no change.

**Where to save**: "In Jellyfin only", checked. "Also in the file" is shown for an MKV, MP4 or M4V without a refusal of
its kind (`UnsupportedContainer`, `Shortcut`, `DiscFolder`), disabled with "Writing names into files comes in a later
version." (`TR_FILE_WRITES`), what a write would take (MKVToolNix and its version; the space an MP4's copy needs) and
`FileWrite.Refusals` in their own words. Otherwise the refusal's sentence, or that only MKV and MP4 files can take a
name.

**Save** checks the rows (a kind needs a name; 120 characters at most), then shows a preview: each change, old (what
Jellyfin shows now: the kept name, or the file's own for a set-aside one) → new, with its kind; "(the file's own name)"
for a reset, "no change to what is shown" for a set-aside name's reset, "back to the file's own name" or "no change" for
the file's own name typed. **Save changes** sends the names in one `POST …/Tracks` (`Target` `jellyfin`; the file's own
name over a kept one goes as a name without a kind), then a `DELETE …/Tracks/{n}` for each reset (a 404 counts as done).
The dialog then closes with a toast. A 400 that names a track ("Track 2: …") is shown under that track; any other error
at the top, in words for its status, with the server's sentence and Try again where it helps; a status code is never
shown. `…/Tracks` has no concurrency check: when two admins rename the same tracks, the last save wins.

Save and Back change their meaning with the mode (Save previews, then applies), so for 400 ms after a change between
editing and the preview both ignore clicks: a double click on Save shows the preview and saves nothing, and a double
click on Back never closes the dialog. A held Enter's or Space's repeated keydowns are refused on both.

The details page's own audio select shows the new names when the page is loaded again: jellyfin-web 12.4's router
can't show the same route again (`appRouter.show` pushes a history entry and the view doesn't reload for an unchanged
path), so the dialog doesn't try.

The row of tools above the tracks (`.jftn-rename-tools`) is empty and hidden: the place for "Find names with AI".

**The Dashboard page's way in** (`90-main.js`): the AdminScript module is a script of its own, with its own kit, so the
ClientScript puts `openRenameDialog(itemId, { trigger, onClose })` on its double-load guard, `window.__jfkit.jftn`. It
opens this dialog for an administrator, never on the TV layout, and calls `onClose` once when the dialog closes (saved
or not); it resolves whether it opened one (false for a viewer, the TV layout or an id that isn't 32 hex digits).

## Settings

| Setting | Default | Checked on save |
| --- | --- | --- |
| `EnableContextMenu` | `true` | |
| `MkvToolNixFolder` | empty (`%ProgramFiles%\MKVToolNix`, then `%ProgramFiles(x86)%\MKVToolNix`; on Linux `/usr/bin`, then `/usr/local/bin`; never the PATH) | empty, or a full path on a local drive, at most 1024 characters; either slash, saved with backslashes and without a trailing one. Refused: a relative path, a device or NT path (`\\?\`, `\\.\`, `\??\`, in either slash), a share (`\\server\share`) or a mapped network drive, since a program will run from it. On Linux: a path from `/`, not `//`, no backslash, not in a network mount (`Mounts`; a mount whose type can't be told is taken), refused with `/usr/bin` as the example |
| `SetCommentaryFlag` | `true` | |
| `NamePattern` | `Commentary with {people}` | 1 to 120 characters, one line |
| `GenericNameWords` | ENG, en, English, DOLBY, Digital, Plus, AC3, EAC3, DD, DD+, DDP, TrueHD, Atmos, DTS, DTS-HD, MA, Master, ES, X, AAC, HE, MP3, Opus, FLAC, PCM, LPCM, Stereo, Mono, Surround, ch, 1.0, 2.0, 5.1, 7.1 | one word per entry, no spaces, at most 40 characters and 200 words; duplicates (ignoring case) and empty entries dropped |
| `CandidateScanSchedule` | `Weekly` | `Weekly`, `Daily` or `Manual`, in any case, saved as written here |
| `AnthropicApiKey` | empty | write-only (below); one word of at most 512 characters |
| `Model` | `claude-opus-5-5` | a model id: letters, digits and `. _ : @ / -`, at most 100 characters |
| `MaxSearchesPerItem` | 8 | 1 to 20 |
| `MonthlyCapUsd` | 10 | 0 to 1000, in cents |
| `AutoApply` | `false` | |
| `AutoApplyTarget` | `Jellyfin` | `Jellyfin` or `File` |
| `AutoApplyMinConfidence` | 0.85 | 0.5 to 1: below that a proposal is a guess, which always waits for review |
| `EnableWebUi` | `true` | |
| `ReportWebAnchorProblems` | `true` | |

`Mp4KeepOriginalUntilChecked`, which never changed what the writer does, was removed in 0.12.16; a settings file that
still has it loads, the value ignored.

`GET /TrackNames/Admin/Settings` answers `TrackNamesSettingsDto`; `POST` takes `TrackNamesSettingsChangeDto`, where
a field left out (or null) keeps its value, checks every field before it saves anything (a 400 that names the field),
saves only when something changed, and answers the settings as saved. The log says who saved and which fields changed,
never a value. The rules are `Settings/SettingsRules`, the same for both ways a save arrives.

**A save through Jellyfin's own `POST /Plugins/{id}/Configuration`** (`Plugin.UpdateConfiguration`) is checked by the
same rules, field by field. Jellyfin reads the JSON into new settings, so a setting the JSON leaves out arrives as its
default and is saved as such, like any other value. A field its rule refuses keeps its saved value, with a warning that
names the field and why, never the value; a missing or null `GenericNameWords` is refused and kept too. Then one line
says which fields changed: `Track Names' settings were saved from Jellyfin's plugin page: ...`. Both saves run one at
a time (`SettingsRules.OneSaveAtATime`), so a Jellyfin save can't write back the old key while the Settings tab
replaces it.

**The API key is write-only.** It is stored in the settings file and nowhere else, and no answer ever holds it:

- `PluginConfiguration.AnthropicApiKey` is `[JsonIgnore]`, so Jellyfin's own `GET /Plugins/{id}/Configuration` leaves
  it out, and a body sent to Jellyfin's `POST /Plugins/{id}/Configuration` can't set it. `Plugin.UpdateConfiguration`
  keeps the stored key on such a save; only the Settings tab's save (`Plugin.SaveSettings`) changes it.
- The settings DTO has `AnthropicApiKeySet` in its place; the Diagnostics entry `Settings` the same.
- A change sets it with `AnthropicApiKey` (trimmed; empty means no change) and removes it with
  `ClearAnthropicApiKey: true`; both at once is a 400. The log says `AnthropicApiKey (set)`, `(replaced)` or
  `(removed)`, and an error about the key never quotes it.
- On the page the key field is a password field (`autocomplete="new-password"`), always empty when the tab loads and
  emptied after a save; a key typed there is sent once with a save. **Remove the key** asks first.

## Tracks

`TrackReader` reads a video's audio tracks from Jellyfin's stored streams (`IMediaStreamRepository`, one query per item,
`Type = Audio`): Jellyfin's database only, never the file. It keeps the file's own audio (`IsExternal` false; an audio
file beside the video is not part of it) in stream order, and gives each track its **audio position**, from 1: the
n-th audio track of the file, as mkvpropedit (`track:aN`) and ffmpeg (`a:N-1`) count. Jellyfin numbers external
subtitles and audio before the file's own streams, so the stream index isn't the position. Each version of a movie or
episode is its own item with its own streams; `ReadVersions` reads the item and each of its versions.

Each track carries the name Jellyfin stores (`StoredTitle`) and the file's own name (`FileTitle`). They are the same
unless the track has a name kept in Jellyfin: `IFileTitleSource` (`OverrideStore`) then answers the file's own name,
when the stored name is the kept one. `NoStoredNames` says they are the same, for streams the probe is about to save.

**Fingerprints**, for a kept name put back after Jellyfin reads a file again:

- `FileIdentity` is the file's path, size and last-write time (UTC). `FileIdentity.FromItem` takes them from the item
  (`Path`, `Size`, `DateModified`), so no disk access; `FileIdentity.FromFileSystem(path)` takes them from one look at
  the file's directory entry (never a read of the file), for code that runs while Jellyfin reads the file again.
  The two differ for a while: on a refresh, 12.4 sets `DateModified` as soon as it sees the file's time moved by more
  than a second, before the providers run (`MetadataService`), but sets `Size` only when it saves the item afterwards,
  so during the probe the item has the new time with the old size. Jellyfin reads a file again only when its time
  moved by more than a second. `FileIdentity.Compare(recorded, current)` compares the times **to the whole second, in
  UTC** (a time without a kind is UTC; file systems and the database keep different precision) and is `Same`; `Moved`
  (another path, the same size and time); `Changed` (another size or time: replaced or remuxed); or `Unknown` (a side
  that doesn't know).
- `TrackFingerprint` is a track's position, the file's audio-track count, codec, channels, language (`und`, `mis` and
  `zxx` count as none), the item's run time (no stream stores its own duration) with a 2-second tolerance, the bit rate
  within 10 % of the higher, the sample rate, the codec profile and the channel layout (the last four ignored when a
  side doesn't know them); and the file's own name, compared on its own. `TrackFingerprint.Match(recorded, current)`
  is `Same`, `SameTrackNewTitle` (the file's name changed, nothing else) or `Different`; `Differences` names the fields.
- `TrackFingerprint.Check(recordedFile, recorded, current)` is the rule for putting a name back: the track at the
  recorded position must match; when the file is the one recorded (`Same` or `Moved`) that is enough; otherwise, if
  another of the file's audio tracks matches the fingerprint too (two stereo AC3 commentaries alike in everything but
  their place), the answer is `Ambiguous` and the name is not put back by itself.

## Candidates

A track is a **candidate** when it isn't the file's first audio track and its name names nothing: empty, or only the
generic words (`GenericNameWords`), or those and the words of one kind. `TrackNameWords` cuts a name into words at
spaces and punctuation (`, ; : | / \ ( ) [ ] { } _ @`, dashes), without case; `Audio`, `Track`, a one- or two-digit
number, a channel layout (`6.1`), a number with a unit (`192kbps`, `2.0ch`, `48kHz`, `24bit`, `128 kb/s`) and a unit
on its own count as generic too; a hyphenated word is looked at without the hyphen (`E-AC3`), then in parts
(`HE-AAC`, `DTS-ES`). The kind words are built in: `Commentary`, and the same word in German, French, Spanish, Italian
and Dutch (`Kommentar`, `Commentaire`, `Comentario`, `Commento`, `Commentaar`, and their plurals); `Descriptive`,
`Description`, `Described`, `AD` (an audio description); `Isolated`, `Score` (an isolated score). So "ENG - DOLBY",
"Dolby Digital Plus 5.1", "DTS-HD Master Audio 5.1", "DD 2.0 @ 192 kbps", "DTS:X", "en", "Commentary", "Commentary #1",
"Kommentar" and "English AD" are candidates; "Commentary with Ridley Scott", "Director Commentary", "Cast Commentary",
"Original Mono" and "French" are not.

The **score** adds up the evidence, each piece a stable code and a sentence (`CandidateReasons`):

| Code | Points | When |
| --- | --- | --- |
| `EmptyName`, `GenericName` | 0 | The name is empty, or only generic words. |
| `KindOnlyName` | 2 | The name is the words of one kind, such as "Commentary". |
| `FewerChannels` | 1 | Stereo or mono under a first track with more (a 5.1 core under 7.1 doesn't count). |
| `LowerBitRate` | 1 | At most half the first track's bit rate. |
| `SameLanguage` | 1 | The first track's language (both known). |
| `CommentFlag` | 2 | The file flags it a commentary. |
| `VisualImpairedFlag` | 2 | The file flags it for the visually impaired (an audio description). |

The **kind** (`commentary`, `audio-description`, `isolated-score`) is recorded only when the name or a flag says it,
and only when they agree on one; otherwise it stays empty.

A track is **not listed** when its score is 0; when its language and the first track's are both known and differ (a
dub: "English" under a Japanese first track) unless a kind word or a flag says otherwise; or when it has more than two
channels (a compatibility core, "AC3 5.1" under TrueHD 7.1) unless a kind word or a flag says otherwise.

Jellyfin doesn't store the commentary and visually-impaired flags, so `DispositionProbe` reads them with Jellyfin's
ffprobe (`IMediaEncoder.ProbePath`): `-select_streams a -show_entries stream=index:stream_disposition=comment,visual_impaired
-of json`, no shell, below normal priority, at most 2 at once, 30 seconds each. Only the files with candidate tracks are
probed, and only a full path on a local drive to a file that is there. In this version a share (`\\server\share`,
`//server/share`), a mapped network drive or a Linux network mount is not probed (`NotLocal`), told from the path and
the drive's or mount's type alone, with no look at the file, so a share that doesn't answer can't hold the scan up; on
macOS every full path but `//server/share` counts as local (see **Network mounts on Linux**). A file whose audio count
differs from Jellyfin's gives no flags (`Mismatch`); so does a timeout or a failure. A run counts as timed out only
when the timer's kill reached a running ffprobe: one that ended by itself as the time ran out is a normal run. It only
reads the file.

**The scan** (`CandidateFinder`) is the task **Track Names: Find unnamed commentary tracks** (category Track Names),
weekly on Sunday at 04:30 by default, daily at 04:30, or only when run by hand (`CandidateScanSchedule`). The setting
decides the kind of schedule: at startup and after each save `CandidateScheduleKeeper` replaces triggers of another
kind; a day or time changed on Jellyfin's Scheduled Tasks page is kept. A scan:

1. reads the ids of the movies, episodes, music videos and plain videos (`Video`: a home-video library's, and a split
   movie's further parts, `cd2` and on) in the libraries, alternate versions included (12.4 hides owned items unless
   asked); then the items 500 at a time, skipping the dismissed ones before reading anything. Left out: extras (an
   `ExtraType`), virtual items, channel and Live TV items, a `.strm` or other shortcut, and a file in a library that is
   turned off (by its folders, since owned items aren't always filed under their library);
2. reads each item's tracks and keeps the items that may have a candidate track (a file that can't be read is counted
   and skipped);
3. probes those files for their flags, reusing an earlier probe of the same file (the same item, path, size and time);
4. scores them with the flags and saves the items with a listed track, highest score first, then the newest item.

One scan runs at a time. Progress is 0 to 70 while reading, then 70 to 100 while probing. A cancelled or failed scan
keeps the earlier candidates and records only how it ended.

**`data/tracknames/candidates.json`** (the kit's JSON store, schema 1) holds `LastScan` (its times, counts and
outcome), `Candidates` (each item with its file, tracks, reasons and probe) and `Probes` (every probed file's result,
listed or not, so the next scan doesn't probe an unchanged dub again). **`data/tracknames/dismissed.json`** (schema 1)
holds `Dismissed`: the items marked "Not a commentary", each with its file (path, size, time) as it was, who and when.
A dismissal is written there first, then the item leaves the candidates; a scan saving its result leaves out every
item dismissed by then, so a dismissal made while a scan runs wins. A dismissal is kept, even when the file changes
(its recorded file tells), until it is taken back; then the next scan can list the item again. A file either store
can't read leaves it read-only (never emptied): the scan then fails with the kit's message, and the API answers 503.

## Names kept in Jellyfin

A name set through the API (target `jellyfin`) is written to Jellyfin's stream rows, the `Title` Jellyfin shows in the
track menus, and kept in **`data/tracknames/overrides.json`** (the kit's JSON store, schema 1): `Items`, by item id,
each with its `Name`, its `File` (path, size, last-write time and `Sample` when renamed) and `OrphanedUtc`, and its
`Tracks`: the
audio position, the track's `Fingerprint` (with `FileTitle`, the file's own name), the `Name`, `Kind`, `Source`
(`manual`), `ChangedBy`, `ChangedUtc` and `State` (`Applied`, or `Stale` with `StaleReason`, `StaleDetail` and
`StaleUtc`). The store is read once and kept in memory; changes go through one queue, in order, off the caller's thread,
and every change waiting when a write starts goes into that write (a refresh of a library with many kept names costs a
few writes, not one per item); a change that throws fails alone. A file it can't read leaves it read-only: no name is
put back, renames answer 503, and the file is left as it is.

`Sample` (`FileSample`) is a SHA-256 of the file's length, its first 64 KiB and its last 64 KiB: taken at a rename and
whenever a changed file becomes the record's, only when the file on disk is the identity recorded. It is read again
only in one case: a file with the recorded size and another last-write time (`Changed`). An equal sample means the
same content (a touch, or tags rewritten in place by a tool that keeps the layout): the file counts as the recorded one,
and the record takes the new time. Another sample is today's `Changed` (a remux of the same size writes another header
and end). A Blu-ray or DVD folder has no sample.

**Jellyfin replaces the rows each time it reads a file again** (a scan of a changed file, a refresh, "Search for
missing metadata", "Replace all metadata"): `FFProbeVideoInfo` saves the probed streams, deleting and re-inserting the
item's rows, and a shortcut's stored rows are saved again too. So the plugin puts **a decorator around
`IMediaStreamRepository`** (spike TR-S1): plugin registrators run after the server's own registrations, so the last
registration of the interface is the server's singleton (`MediaStreamRepository`, `ApplicationHost.cs:563` in 12.4).
`StreamRepositoryDecoration` registers that type as itself and the interface as the decorator around it; reads pass
through. Inside `SaveMediaStreams`, for an item with kept names only, it takes one look at the file
(`FileIdentity.FromFileSystem`, a stat, no read; for a Blu-ray or DVD folder, which is a directory, the item's own
`FileIdentity.FromItem`: the folder's time and the size the probe found), reads the incoming audio with
`NoStoredNames`, and decides per track (`OverrideRules.Decide`):

| The file | The track | Then |
| --- | --- | --- |
| `Same` or `Moved` (or `Changed` with the recorded size and sample) | `Same` | The name goes into the incoming rows, so it is saved with them: no window with the file's name. A moved file's new path (a touched file's new time) is recorded. |
| any | `SameTrackNewTitle`, the new title is the kept name | Changed file: the file now says it, the record goes. Otherwise the name is applied. |
| any | `SameTrackNewTitle`, the new title says nothing (empty, generic words, or the words of one kind) | The name is applied; the record keeps the new file title. |
| any | `SameTrackNewTitle`, another real name | `Stale`, `FileNamed` (the detail is the file's name): the file's own name is shown. |
| `Changed` | `Same` (no other track alike) | The name is applied; the record takes the new file. Its length is checked after the save (below). |
| `Changed` | `Ambiguous` (another track alike in everything the database stores) | `Stale`, `Ambiguous` ("Alike: track N"). A file of the recorded size whose sample matches isn't `Changed` (above); a swapped remux, a record without a sample, and a disc folder whose time changed go stale. |
| any | `Different` | `Stale`, `TrackChanged` ("Differs in ..." or "The file has N audio tracks"). |

A stale name is never put back by itself; it stays in the record (and the API) until it is renamed again or reset. On
a changed file the run time is the item's old one during the probe, so the decorator leaves the length out and
checks it in `ItemUpdated`, with the file titles it saw: a track whose length differs goes stale and gets the file's
name back.

The decorator **never throws into Jellyfin's save**: every step of its own is caught (a warning once per item, then
debug; the `Errors` count), and the incoming rows are restored before Jellyfin's save goes on. It resolves the applier
(and through it `ILibraryManager`) only on a save, and the library only when it needs an item. It writes no file: the
store's change is queued. It holds the item's lock across the save (at most 10 seconds, then goes on without it), so a
rename, a reset and a save of one item run one at a time. A rename never writes rows it read before waiting for the
store: it reads them again under the lock, writes the names into them when their audio tracks are the ones it named,
and otherwise (Jellyfin read the file again meanwhile, its save having given up the wait) decides the new names
against the new rows by the table above. The check after Jellyfin's `ItemUpdated` reads the record again once it has
the lock too, so one that waited for a rename compares the rows with the rename's names, not the ones before it.

**When it can't wrap** (a factory registration, such as another plugin's decorator; a keyed or scoped one; none at
all), it registers nothing in its place, logs one warning at startup with the reason, and the fallback does the work.
The same holds when it is registered but Jellyfin never made it (another plugin registered its own repository after
Track Names'): the status is active only when it is registered **and** in use (`DecoratorStatus.InUse`, checked at
startup after resolving the repository). A failure the applier didn't catch itself (getting it, for one) is logged
once.
`TRACKNAMES_DEBUG_NO_DECORATOR=1` turns it off in a Debug build (never in a Release build), to try the fallback.

**Safety nets**, with or without the decorator (`OverrideWiring`, after the kit's startup gate):

- `ItemUpdated`: an item whose rows don't show its applied names (or with a check left by the decorator) is put back
  at once, under the item's lock. Without the decorator the file's name shows from Jellyfin's save to this event.
- A pass at startup, and the daily task **Track Names: Re-apply track names** (04:15; category Track Names): every
  record is checked against its item (`FileIdentity.FromItem`, or one look at the file when the item's identity is
  unknown); a record whose item is gone is orphaned. The daily pass also prunes.
- `ItemRemoved`: the record is kept **orphaned** for 30 days, then pruned. `ItemAdded`: a new item whose file is a
  record's file moved (`Moved`: the same size and time, another path) and whose tracks check `Same` takes the record;
  a copy (the old file still there, the record not orphaned) does not. An orphan's own item coming back takes it back.

**Shortcuts** (`.strm` and other shortcuts) can't be named: Jellyfin saves their stored rows again instead of reading a
file, so the rules above have no file to go by; the API answers 400 (the candidate scan skips them too).

**Reset** (`DELETE`) puts the file's own name back in the rows and removes the track from the record (the record when
it was its last); for an item no longer in the library only the record. A name equal to the file's own is a reset.

**Names** (`TrackNameRules`): trimmed; empty means no change; 1 to 120 characters (counted as code points); one line,
no control characters, no line or paragraph separators, no text-direction controls (U+202A to U+202E, U+2066 to
U+2069); no `/` or `\`; valid text; at least one letter, digit, punctuation mark or symbol (not only U+200B and the
like). A kind is `commentary`, `audio-description` or `isolated-score` (any case) or empty; a kind with an empty name is
a 400. The rules hold for every caller of
`ITrackNamesTrackNames`, the service the later tabs and the research use.

## History

Every change is logged in **`data/tracknames/history.json`** (the kit's JSON store, schema 1, `Entries` oldest first),
written through the same kind of queue as `overrides.json`: every entry waiting when a write starts goes into that write,
and an entry that can't be saved is logged and lost (the change itself stands). An entry has its `Id`, `ChangedUtc`,
`ChangedBy` (the user; null for an API key and for the plugin itself), `Source` (`manual`, `system`; `ai-reviewed` and
`ai-automatic` are kept for the research), `Kind`, `Where` (`jellyfin`, `file`; none for a dismissal), the item (`ItemId`, `ItemName` with an episode's series, `VersionName` by Jellyfin's rule for a version's
name, `Path`), the `AudioPosition`, `OldName` and `NewName`, a `Detail`, and for Undo the track's `Fingerprint` and the
whole kept record before and after (`Before`, `After`). The kinds:

| Kind | Source | When | Undo |
| --- | --- | --- | --- |
| `rename` | `manual` | A name kept or changed (`OldName` is the name shown before). A rename to the same name, kind and track records nothing. | Puts `Before` back. |
| `reset` | `manual` | A kept name removed (a reset, or a rename to the file's own name). `NewName` is the file's name. | Puts `Before` back. |
| `stale` | `system` | The applier marked a name stale (`Detail`: the reason and its detail). | No. |
| `dropped` | `system` | The file now says the kept name, so the record went. | No. |
| `dismiss` | `manual` | An item marked "Not a commentary" (each, also from the many-items route). | Takes that dismissal back. |
| `restored` | `system` | A write into the file that didn't check out and was put back (`Where` `file`; `Detail`: why), also one put back at the start after Jellyfin stopped during it. | No. |
| `restore-failed` | `system` | A write that didn't check out and couldn't be put back: the job is `NeedsAttention` and keeps its backup. | No. |
| `backup-discarded` | `manual` | A `NeedsAttention` job settled with **Keep the file as it is now**: the backup deleted, the file left as it is (for a job whose write checked out, only when even recording the write failed). | No. |
| `undismiss` | `manual` | A dismissal taken back. Through `DELETE …/Dismiss` (Dismissed's Undo) it is the undo of the item's `dismiss` entry for that dismissal, which is marked `UndoneBy` (so History offers no Undo there that could only fail), with `UndoOf`; without one (an older history) it stands alone. | No. |

The system entries are written only after the store's write they describe succeeded. Pruned orphans are not logged.
Entries older than 365 days are removed by the daily **Re-apply track names** task, before its pass.

**Undo** restores the kept record exactly as it was before the change (a stale one stays stale; none means the file's
name), under the item's lock, the same way it was changed: `jellyfin` through the rename path (the rows and
`overrides.json`). One exception: an applied name whose recorded track no longer checks `Same` against the track now
(the rows changed under a later rename, before anything looked) comes back **stale** (`TrackChanged`, with what
differs) and is never written; the undo's entry says so in its `Detail`. The kept name is checked again inside the
store's change, so a change that lands without the lock in between is refused too. Undos run one at a time, from
reading the entry to recording the undo, so two administrators undoing one entry get `AlreadyUndone` the second time.
A reset records the track as it is when reset (also through `DELETE`), so the reset of a stale name can be undone. It
answers 409 with a `code` and says why when the track changed since:

| Code | When |
| --- | --- |
| `RenamedSince`, `ResetSince` | The kept name isn't the one the entry left (a later rename or reset). |
| `Stale` | The name went stale since (the reason is in the message). |
| `TrackChanged`, `FileTitleChanged` | The track isn't the one renamed (it differs, or is gone), or the file's own name changed. |
| `NotInLibrary` | The item isn't in the library. |
| `DismissalChanged` | The item was dismissed again, or its dismissal taken back, since. |
| `AlreadyUndone`, `NotUndoable` | The entry was undone already, or is a system entry or an undismissal. |
| `FileNotAvailable` | A `file` entry without its write's record (`FileWrite`). |
| `JobRunning` | A write into the item's file is queued or running. |

A `file` entry (a name written into the file) is undone in the file, by a file job of the kind `undo` (below): the
track's old name written back, and the commentary flag set back as it was before (`--delete flag-commentary` when the
write set one that wasn't there). The job refuses with `TrackChanged` when the file has no track with the written
track's UID any more, and with `RenamedSince` when the file's name isn't the one the write left, or a name kept in
Jellyfin isn't the one the write left (the file's size and time aren't compared, so a later write to another track
doesn't block it). The request waits for the job's end and answers the undo's entry, or 409 with the job's refusal
code.

An undo is an entry itself (`rename`, or `reset` when it removed the name, with `UndoOf`), and the entry undone gets
`UndoneBy`. Undoing the undo redoes; once the later change is undone, the earlier one can be undone again. The list is
newest first by `ChangedUtc`, the later written first at the same time.

## Writing into a file: the check

`GET /TrackNames/Items/{id}/Tracks` (and the answer of a rename) carries `FileWrite`: what writing a name into the
file (Part 2) could do now, read only (`FileWriteCheck`). It looks at attributes and opens the file twice without
reading it (below); the writers will check everything again. A check that fails unexpectedly answers `CheckFailed`
(a warning in the log the first time, then debug) and the tracks are answered anyway. In order:

- **The file's kind**: a shortcut (`Shortcut`), a Blu-ray or DVD folder or a disc image (`DiscFolder`), or a container
  other than MKV, MP4 or M4V (`UnsupportedContainer`; by the extension, Jellyfin's container agreeing; a file whose
  extension and Jellyfin's container disagree, an MPEG transport stream named `.mp4` say, is told so) end the check.
  The writers then go by what their own tools read, never by the name: `mkvmerge -J`'s container type must be
  Matroska (`NotMatroska`, naming the type it read) and ffprobe's `format_name` must be its MP4 reader (`NotMp4`).
- **The path**, told without the disk: a device or NT path (`DevicePath`), a share, a mapped network drive or a Linux
  network mount (`NetworkPath`; see **Network mounts on Linux**), not a full local path, or not in its normal form
  (`NotFullPath`: `Path.GetFullPath` must give it back unchanged, so no `.` or `..` parts, doubled separators, or parts ending in a dot or a space). Then the deepest library folder holding it
  (`NotInLibraryFolder`), which must be there (`LibraryFolderMissing`: a drive not mounted must never look like files gone) before
  anything below it is read; then no link from it down to the file (`Link`: any reparse point, or a part that can't be
  read; the library folder itself is the first part looked at); then the file (`FileMissing`, a folder is
  `DiscFolder`), its read-only flag (`ReadOnly`), its hard links (`HardLinked` when it has more than one:
  `GetFileInformationByHandle` on Windows, `statx` on Linux, opened shared; writing would change the other name's file
  too, a torrent client's seeding copy, say), and whether it can be opened alone (`InUse`: opened with
  `FileShare.None` and closed at once, nothing read; it fails while ffmpeg transcodes the file or extracts its
  trickplay images, chapter images, subtitles or keyframes). The exclusive open is kept as short as it can be, since
  nobody else can open the file for that instant; it is used only here, and later right before a write. On Linux its
  lock is advisory, so only programs that lock the file are seen.
- **Playback**: a session playing the item (`Playing`, by the session's media source, else its item) or transcoding it
  (`Transcoding`: its transcoding info or play method). Jellyfin 12.4's transcode manager lists no jobs, and a session
  gets its transcoding info when ffmpeg starts but its playing item only when the client reports playback, so a
  session transcoding without a playing item is `Transcoding` too, when the session was active in the last 2 minutes:
  Track Names can't tell which file it reads. Jellyfin keeps a session's transcoding info after the transcode ends,
  so an older one isn't counted (it would block every write). On Windows the open file (`InUse`, above) is the check
  that counts, and the writers look again right before writing. On Linux the open is advisory and doesn't see ffmpeg,
  so a transcode without a playing item whose session has been idle for over 2 minutes isn't seen there.
- **MKV**: `MkvToolNix` (`Found`, `Folder`, `FoundIn` `setting`, `path` or `default`, `Version`, `Problem`): the folder
  set in Settings and only it; else where MKVToolNix installs itself: `%ProgramFiles%\MKVToolNix`, then
  `%ProgramFiles(x86)%\MKVToolNix` on Windows, `/usr/bin`, then `/usr/local/bin` on Linux. The PATH is never searched:
  a program runs from the folder, and a PATH entry can be any folder a user can write to. Both mkvpropedit and
  mkvmerge must be there, and `mkvpropedit --version` must answer with a version (run once per program file: its path,
  size and time; 10 seconds at most). A request waits for it 2 seconds at most; a version still coming is
  `Checking` (`MkvToolNix.Checking`), and the next request finds it kept. Else `NoMkvToolNix`, with what was found.
- **MP4 and M4V**: `SizeBytes`, the drive's `FreeBytes` and `NeededBytes`; a write copies the file beside itself, so it
  needs the file's size and 1 % more, and 1 GiB to spare (`NotEnoughSpace` below that, with both sizes in its text).
  `EstimateLowSeconds` and `EstimateHighSeconds`: the copy and its check, (2 passes, 4 with the index first, + 1) ×
  the size at 250 and at 150 MB/s; the dialog says it before the save.

`Available` is true when no reason applies. Each reason is a `Code` and a `Text` for the dialog.

### Network mounts on Linux

Windows names a mapped drive's type from its own table, without connecting (`DriveInfo.DriveType`). On Linux,
`Files/Mounts` reads the kernel's list of mounts, `/proc/self/mountinfo` (kept 5 seconds, since a scan asks for every
file), and never the path or the mount: .NET's `DriveInfo.DriveType` there calls `statfs` on the mount, which waits on
a hard NFS mount whose server is gone. The mount holding a path is the one with the longest folder that is the path or
a parent of it, whole names only (`/mnt/nas` doesn't hold `/mnt/nasty`), the later line of two on one folder (mounted
over it), after the path's `.` and `..` parts are taken out by name; the kernel's `\040`-style escapes are read. Its
type is the network's for NFS, SMB/CIFS (`cifs`, `smb3`), 9p, AFS, Ceph, GlusterFS, Lustre and the like, an
automount point (`autofs`: once mounted, the mount on top decides), the FUSE types that reach a server (`fuse.sshfs`,
`fuse.rclone`, `fuse.s3fs`, ...), and any other FUSE mount whose source names a server (`user@host:`, `https://`);
anything else is a local disk (ext4, XFS, Btrfs, ZFS, `fuseblk`, a mergerfs pool, Docker's overlay). A bind mount, a
Docker volume included, shows the type it comes from, so a folder bound in from the host's NFS mount is the network's.

**Fail-safe**: when the list can't be read (or no mount holds the path), the type is unknown and counts as the network:
no write, no probe. The check is there to keep writes off a share, and without the list a share can't be told from a
local disk; a refusal costs only a name kept in Jellyfin instead, and every Linux system Jellyfin runs on (Docker
included) has `/proc`. On Windows an unknown drive stays local, as before (Windows knows every mapping). The MKVToolNix
folder setting refuses only a mount known to be the network's. Not seen: a symbolic link above the library folder that
leads into a network mount (a junction on Windows isn't either), and a mergerfs pool with a network branch. macOS
keeps 1.0.0's behaviour: only `//server/share` counts.

## Writing into a file: the MKV writer

`POST /TrackNames/Items/{id}/Tracks` with every entry's `Target` `file` starts a **file job** for an MKV, MP4 or M4V
file (202, the answer's `FileJob`, its `Container` `mkv` or `mp4`); a reason of the check above is a 409 with its code.
The MP4 writer is below; the queue, the saves, the end states and the settling are the same for both. One
request's entries all go to one target (a mix is a 400). An entry whose name is the file's own goes through the
Jellyfin path (the kept name let go); the rest are written. A commentary (kind `commentary`, with
`SetCommentaryFlag` on) gets the commentary flag; no other kind changes a flag. While an item has a job queued or
running, its renames, resets and undos are 409 `JobRunning`, and the dialog shows **Also in the file** greyed out with
why.

**One at a time**: one worker for the whole server (a FIFO `Channel`) runs the jobs in order; a job for one file never
overlaps another. Each job is saved to `jobs/<id>/job.json` at each step, so a restart knows where it stopped. A save
reaches the disk before it answers (`DurableFiles`: a temporary file flushed, then moved over the old one with
`MoveFileEx(REPLACE_EXISTING | WRITE_THROUGH)` on Windows, `rename` and an `fsync` of the folder elsewhere). A save that
fails before the write ends the job `Failed` / `Error` with nothing written; one that fails after keeps the job's state
in memory, so the queue goes on. Any exception in a job ends that job (put back first when it holds a backup), never the
worker:

| State | What happens |
| --- | --- |
| `Queued` | Waiting its turn. |
| `Checking` | The item read again (still a video at the same path), the check above run again (`FileWriteCheck`: playing, hard links, in use, …), then `mkvmerge -J` (60 s at most): the file's audio tracks must match Jellyfin's stored ones by count, order, codec, channels, language and title (`TracksDiffer`; not Matroska: `NotMatroska`), and no track to write may have a TITLE tag of its own (`TitleTag`, below). The edits are worked out per track by its UID; nothing to change ends as `NoChange`. ffprobe reads the file before (`ProbeFailed` when it can't), and the check is run once more right before the write. |
| `Writing` | The library watcher is told the file changes (`ReportFileSystemChangeBeginning`, refcounted per path, `…Complete` after), the backup is taken (`MkvBackup.Take`: the bytes before the first cluster and the end after the clusters or the last 4 MiB, 512 MiB each at most, with 64 KiB guards of the clusters hashed; `Backup` when it can't be), the state is saved with the file's identity and its tracks and streams before (`TracksBefore`, `StreamsBefore`), on the disk before `mkvpropedit` starts (2 minutes at most, killed with its tree after): `<file> --ui-language en --gui-mode --flush-on-close --edit track:=<uid> --set name=<name>` (on Linux and macOS without `--ui-language`, with `LC_ALL` and `LANG` set to `C.UTF-8`) (and `--set flag-commentary=1`, `=0`, or `--delete flag-commentary`), each argument through `ProcessStartInfo.ArgumentList`. |
| `Verifying` | `mkvmerge -J` again: the same tracks, UIDs, codecs, channels, languages and TITLE tags, the names and flags asked for, and every other track as it was (a missing flag counts as off); then ffprobe: the same streams, the new titles and the comment dispositions. |
| `Restoring` | Any problem (exit 2, a timeout, a kill, a check that fails, an exception) puts the backup back (`MkvBackup.Restore`, refused when the guards don't match: the file was replaced): the file opened for writing while players may keep reading it, the head and tail streamed in, then read back by their hashes. A restore that throws (the file held by another writer, a full disk) is tried 3 times, a second apart. `Failed` / `Restored`, with a `restored` history entry, then the backup deleted. The restored file's last-write time is the restore's and is never set back (a backup program that copied the half-written file must see it changed again); the item's `DateModified` and `Size` take it instead (`ItemUpdater`, no titles), as after a write, so Jellyfin doesn't see a changed file and prune (skipped when the item is gone or the file wasn't touched). A restore that fails leaves `NeedsAttention` / `RestoreFailed` with the backup kept (or a message that it is gone), a `restore-failed` entry and a line in Diagnostics. A job whose write checked out is never restored. |
| `Recording` | Saved with `WriteChecked` and `FileAfter` before anything else: from here on the job is only recorded, never put back, and a backup left over is only deleted. The backup deleted; the history entry (`Where` `file`, `FileWrite` with the track's UID, the names and flags before and after, and the file before and after) and the kept name let go (`FileWriteRecorder`). |
| `Refreshing` | No refresh: Jellyfin's records are updated as they would be after one (`ItemUpdater`): the stored audio rows get the written titles (`StreamRows`, under the item's lock), and the item's `DateModified` and `Size` the file's new time and size, saved with `UpdateItemAsync(…, ItemUpdateType.None)` (no savers, no NFO) after the lock is let go: 12.4 raises `ItemUpdated` inside that call, and the applier's handler takes the same lock (it would wait its 10 s for it). The handler runs as after any save, so nothing a real probe saves slips past it. On 12.4 a file counts as changed only when its time is more than a second from `DateModified` (`BaseItemExtensions.HasChanged`); that check alone drives the probe, the pruning of extracted data ("File changed, pruning extracted data") and a refresh at the next scan. With the time matched, a scan neither probes nor prunes, and the overview and images stay. Then the chapter images (`ChapterImages`): 12.4 names them `<DateModified ticks>_<chapter start ticks>.jpg` (`PathManager.GetChapterImagePath`), and `ChapterManager.RefreshChapterImages` keeps only those named for the item's time now, so a Replace all metadata with chapter images not extracted "during library scan" would drop them all (and the daily Extract Chapter Images task would make them all again). Each image in the item's chapter folder is copied to the name for the new time (its last-write time kept), the chapters saved through `IChapterManager.SaveChapters` pointing at the copies (`ImageDateModified` kept, so the image tags stay the same), then the old files deleted; stopped half way, the chapters still point at files that exist and Jellyfin's next refresh tidies up. It never throws (a warning in the log). The same runs after a restore. The rows read back: `Done` / `Written`, else `Done` / `WrittenNotShownYet` (the names are in the file; Jellyfin shows them after its next refresh). A scan that runs in the moment between mkvpropedit and the update can still see the file as changed and prune; the library watcher is held off the file for that time. |

**The TITLE tag**: a Matroska track can have a TITLE tag beside its name, which mkvmerge shows as `tag_title`, and
players and ffprobe show the tag over the name. mkvpropedit can only replace a track's tags as a whole (its other tags,
ENCODER or DURATION, would go too), so a track to write with a TITLE tag is refused (`TitleTag`) and its name can be
kept in Jellyfin.

**At the start** (`FileJobWiring`, a hosted service, before the worker takes new jobs), every job ends settled or
`NeedsAttention`, never left in a state between: a job left `Queued` or `Checking` is `Failed` / `Interrupted` (never
run again: the request was another moment's), put back first when it has a backup and the file's head and tail differ
from it; `Recording`, `Refreshing`, or `NeedsAttention` with its write checked, is finished (a leftover backup
deleted, never put back; the history entry not written twice); before Jellyfin's records are updated the file is
compared with the write's `FileAfter` and, with MKVToolNix, each written track's UID and name: a file changed since (a
later write, or another program) gets the write's history entry only, and the job ends `Done` / `Superseded` with the
rows and the item's file left as they are; `Writing` or `Verifying` is checked like a write that just ran (`TracksBefore` and `StreamsBefore`,
the guards matching, mkvmerge and ffprobe reading the new names and flags, every other track as it was): when it
checks out it is recorded as a write (`Recovered`), else put back; `Restoring` is put back again (a file gone, or a
backup gone, ends `NeedsAttention` with why). The job's end state is saved before its backup is deleted. The
`restored`, `restore-failed` (the system's) and `backup-discarded` entries have an id made from the job's and the
kind, and a recorded id isn't recorded again, so a job ended again at a later start (its end couldn't be saved) leaves
one line. A job that ended but was stopped before its backup was deleted has it deleted. Without
MKVToolNix a write in progress is put back. Finished jobs are kept 30 days; `NeedsAttention` ones until they are
settled.

**NeedsAttention** has two kinds. A job whose restore failed keeps its backup: no other write into that file starts
(`NeedsAttention`, in the check and in the dialog); renames kept in Jellyfin go on. The restore is tried again once at
each start (logged when the job's state changes, not each time). An administrator settles it on the History tab, or
through the API: **Try the restore again** (`POST /TrackNames/Jobs/{jobId}/Restore`: `Restored`, or still
`NeedsAttention`) or **Keep the file as it is now** (`POST /TrackNames/Jobs/{jobId}/Keep`: `Failed` /
`BackupDiscarded`, the backup deleted). A job whose write checked out but couldn't be recorded (`Error`, `Written` in
the API, `BackupKept` false) has its names in the file: it is never put back, by a start or by an administrator, and
doesn't hold other writes off. Each start tries the recording again; the History tab offers **Finish recording**
(`POST /TrackNames/Jobs/{jobId}/Finish`) and **Keep the file as it is now** (the write recorded as written, or, when
even that fails, `Done` / `WrittenNotShownYet` with a `backup-discarded` entry). Each is a history entry by that
administrator.

`GET /TrackNames/Jobs?itemId=` and `GET /TrackNames/Jobs/{jobId}` answer the jobs (newest first) with their `State`,
`Finished`, `Written`, `Outcome`, `Message`, `Refusals`, tracks and times; the dialog polls the job every second and
shows its step. Diagnostics' `Files` says what MKVToolNix was found (its version, folder and how it was found), the
jobs by state, those that need attention, and the last job.

## Writing into a file: the MP4 writer

An MP4 can't be edited in place safely (a longer name moves the index, and with the index first every chunk offset), so
an MP4 or M4V job copies the whole file with Jellyfin's own ffmpeg and ffprobe (`IMediaEncoder.EncoderPath` and
`ProbePath`, read per job; `Mp4Tools`), checks the copy and swaps it in (`FileJobRunner.Mp4.cs`, the same runner, store,
queue, guards and recorder as MKV). The job's `Mp4` (`Mp4JobFiles`) holds the copy's and the backup's paths, the
original's size, fingerprint, attributes, ffprobe reading and whether its index is first, and the copy's size and
fingerprint once checked: a SHA-256 of the box layout, every box but `mdat` (256 MiB each at most) and the first and
last 64 KiB of `mdat` (`Mp4Layout.Fingerprint`), which tells the original, the copy and a third file apart at a start.

| State | What happens |
| --- | --- |
| `Checking` | The guards (`FileWriteCheck`), ffmpeg and ffprobe found (`NoFfmpeg`), the file's identity taken (its size, last write and `Mp4Layout.Fingerprint`, before anything of it is read: compared again after the read through, before the copy and before the swap, any difference `FileChanged`, "The file changed while it was being read", a checked copy deleted), no copy or backup already beside the file under any job's name (`<stem>.tntmp-<job>.<ext>`, `<file name>.tnbak-<job>`, `<job>` the first 8 hex digits of the job's id) or the names before 0.12.16 (`<stem>.tntmp.<ext>`, `<stem>.tnbak`) (`LeftoverFiles`: an earlier write's or another program's, never deleted), ffprobe's `format_name` its MP4 reader
(`mov,mp4,m4a,3gp,3g2,mj2`; else `NotMp4`, alone and before anything is read through or copied: ffmpeg would remux an
MPEG transport stream named `.mp4` into an MP4), the top-level boxes read (`Mp4Layout`) and every box of the original's index (`Mp4Inventory`, the index read whole, 256 MiB at most; one that can't be read box by box is `Mp4Layout`): a QuickTime movie (major brand `qt  `, which ffmpeg reads as QuickTime, every other brand as ISO) is `NotMp4`; a box of encryption (`encv`, `enca`, `sinf`, `schm`, `tenc`, `pssh`, `senc`, …) is `Encrypted`; a box outside the ones ffmpeg's muxer is proved to write again (`Mp4Check.KnownKept`, below) is `Mp4NotKept`, naming it in words with its path after them (XMP, an `Xtra` box, an iTunes item ffmpeg doesn't write, a channel layout, 360° video or spatial audio, a sample group or track kind by its type or value, …; a box's own boxes aren't named again); top-level boxes that aren't one `moov` and its `mdat`s, or a fragmented file, are `Mp4Layout`; all of these before anything is read through or copied. Then `ffprobe -show_streams -show_format -show_chapters`: no track a copy would drop (`DataTrack`: a `tmcd` timecode or other data track; the chapter text track is kept by `-map_chapters`), no codec ffmpeg can't copy (`UnsupportedStream`: unknown or encrypted), no Dolby Vision a copy would lose (`Mp4NotKept`, below), the audio tracks matching Jellyfin's stored ones (`TracksDiffer`), an undo's tracks as the write left them (`RenamedSince`), the edits worked out (`NoChange`). Then the original read whole as the copy will be (`Mp4PacketRead`: `ffmpeg -hide_banner -nostdin -v verbose -i <file> -map 0 -c copy -f null -`, its per-stream statistics `Input stream #0:N (kind): P packets read (B bytes)` taken from the end of its error output; 2 minutes + size at 10 MiB/s, 3 minutes without I/O; its progress shown): every audio and video track (not a cover) must read as many packets as its header has frames (`nb_frames`, the `stts` total), else `Mp4SampleLayout` ("The copy would change how this file's audio is stored…"): ffmpeg leaves out samples outside an edit list (a trimmed start or end, several edits) and reads PCM in chunks, and a copy keeps only what is read, stored its own way. A file ffmpeg can't read through is `ProbeFailed`. The guards once more. |
| `Writing` | The watcher held off all three names (the job's copy and backup, the file). Free space checked again, the last time (`NotEnoughSpace`, the job `Failed`); the guards after the copy leave the space rule out (the copy is on the drive already). The job saved with its `Mp4`, then `ffmpeg -hide_banner -nostdin -v error -i <file> -map 0 -map -0:d -c copy -map_metadata 0 -map_chapters 0` with, per track, `-metadata:s:<spec> title=<name>` for the new names and for every other named audio and subtitle track again (ffmpeg's MP4 muxer drops names it isn't given), `-disposition:<spec> +comment`/`-comment` only for a flag change, `-movflags +faststart` only when the original has its index first, `-brand <the original's>`, `-strict unofficial` (else the muxer leaves out Dolby Vision's `dvcC`/`dvvC`), `-f mp4 -n <temp>`, each argument through `ArgumentList`. Its progress is the copy's size against the original's; killed with its tree past the time limit (5 minutes + size at 5 MiB/s, twice that with the index first) or after 3 minutes in which ffmpeg reads and writes nothing (its I/O counters: Windows' `GetProcessIoCounters`, Linux's `rchar` and `wchar`); exit not 0 is a failure. On Windows every program Track Names runs is in one job object that kills its processes when the server's process ends (`ChildProcesses`), so an ffmpeg never writes on after a crash; on Linux .NET can't set `PR_SET_PDEATHSIG` in the child, and the next start waits for a copy still being written. The copy is flushed to the disk. |
| `Verifying` | ffprobe reads the copy (`Mp4Check.CompareCopy`): the same streams in the same order with the same codec, codec tag, profile, channels, layout, sample rate, size, pixel format, colours (range, primaries, transfer, matrix), field order, side data (the Dolby Vision record, mastering display, content light level, display matrix), frame count (audio and video: a timed-text track's empty gap samples are the muxer's own) and language, starts within 10 ms, durations within 0.1 s, the same chapters, the same format tags (but the muxer's own), the new names and flags, every other name and disposition as it was; then the copy read whole the same way as the original was (`Mp4Check.ComparePackets`, data streams left out of both): the same streams with the same packets and bytes each; then the copy's boxes (`Mp4Check.CompareBoxes`): every box of the original is in the copy, but the ones the muxer writes its own way (free space, the sample tables but `stsd`, edit lists, `iods`, the chapter track and `chpl`, the encoder tag, a track's `name` and its commentary `kind`, which the checks above compare; sample groups and other kinds are compared by their grouping type and value, `sgpd:roll`, `kind:urn:mpeg:dash:role:2011=dub`). The copy's encoder tag is kept in the job (`EncoderAfter`, with the original's `EncoderBefore`) for the history line. The guards again, without the space rule. Any failure deletes the copy: `Failed` / `Restored` ("The file itself was never changed."), with a `restored` history line; a copy that can't be deleted then is named in the message, and the next start deletes it (its fingerprint). |
| `Swapping` | Saved with the copy's fingerprint, then `Mp4Swap`: the original moved to `.tnbak` and the copy to the name (`File.Replace` on Windows; on Linux a hard link of the original to `.tnbak` and a `rename` of the copy over the name, else two renames), the original's attributes and creation time (Windows) or mode, owner and group (Linux; what can't be set is `NotKept`, said in the job's message and the history line) given to the copy first. The file under the name is identified by its fingerprint and read again by ffprobe, its boxes compared again; then the backup deleted. A step that fails is tried 3 times, a second apart, but the names are read again first: a step that failed part way (`ReplaceFile`'s error 1177, the original moved to the backup's name and the copy not to the name) is followed by the step for the names as they are, never tried again on names it wasn't planned for. |
| `Recording`, `Refreshing` | As for MKV, with `WriteChecked` and `FileAfter` saved first. |
| `Restoring` | A problem after the swap started puts the original back: `.tnbak` renamed over the name (`BackupOverName`, so the name is never empty), then the copy deleted; the item's `DateModified` and `Size` take the file's as after an MKV restore. A put-back that fails is `NeedsAttention` / `RestoreFailed`, the `.tnbak` kept, and blocks other writes into the file. |

**What a copy keeps** (`Mp4Check.KnownKept`): the boxes ffmpeg 8.1's MP4 muxer writes again from what it reads, each
proved on generated files by `Mp4KeptOrRefusedTests` (a real write with the box added, every box of the original in the
copy): `ftyp`, `moov` with `mvhd`, `iods`, `udta` (`meta` with `hdlr` and `ilst`, `chpl`), the tracks (`tkhd`, `edts`
and `elst`, `tref`/`chap`, `udta` with `name` and the `kind`s of the DASH role scheme (`urn:mpeg:dash:role:2011`) the
muxer reads as a disposition and writes again, `commentary`, `dub`, `description`, `caption` and `forced-subtitle` (not
`captions`, `descriptions` or any other, which it drops or rewrites), `mdia` with `mdhd`, `hdlr` and `minf`: `vmhd`,
`smhd`, `nmhd`, `sthd`, `dinf`/`dref`, `stbl` and its tables, with a `roll` sample group only in an AAC (`mp4a`) or Opus
track, the only ones the muxer writes it for: any other grouping type, or `roll` elsewhere, is refused), the QuickTime
chapter track, `mdat`, free space; the sample entries
`avc1`, `avc3` (with `avcC`, `btrt`, `pasp`, `colr`, `clli`, `mdcv`), `hvc1`, `hev1`, `dvh1`, `dvhe` (with `hvcC`, those,
`fiel`, `dvcC`, `dvvC`), `av01` (`av1C`) and `vp09` (`vpcC`) with the same and `fiel`, `mp4v` (`esds`, `btrt`, `pasp`,
`colr`, `clli`, `mdcv`; not `fiel`, which the muxer writes only for some codecs), `mp4a` (`esds`), `ac-3` (`dac3`),
`ec-3` (`dec3`), `Opus` (`dOps`), `fLaC` (`dfLa`), `tx3g` (`ftab`), each with `btrt`; and the iTunes items the muxer
writes (`©nam ©ART aART ©wrt ©alb ©day ©too ©cmt ©gen cprt ©grp ©lyr desc ldes tvsh tven tvnn keyw tves tvsn stik hdvd
pgap cpil covr trkn disk`; not `tmpo`, which ffmpeg 8.1.3 drops). A box inside a data track isn't named again (the track
is refused by its own rule). `©too`, the encoder tag, is the one known change: the muxer writes its own (`Lavf…`); the
rename dialog's preview says so (`FileWrite.EncoderTag`, read by `Mp4Inventory.ReadEncoder`), and the history line.
Dolby Vision: Jellyfin's ffmpeg 8.1.3 writes the configuration record again only when the base layer's signalled
colours match its compatibility id (found on generated files; `Mp4Check.DolbyVisionKept`): profile 5 in a `dvh1` or
`dvhe` entry, any colours; 7.6, 8.1 and 8.6 in any HEVC entry (`hvc1`, `hev1`, `dvh1`, `dvhe`) with limited range,
BT.2020 primaries, the BT.2020 non-constant matrix and PQ; 8.4 the same with HLG. Anything else (full range, the
constant-luminance matrix, a colour left unsignalled, 8.2, profile 5 in an `hvc1` entry, AV1's profile 10) loses it and
is refused before the read.

`Mp4Swap.Next` decides each step from the three names' files (missing, original, copy, other) and where the job wants
to end (the copy or the original); `Mp4SwapTests` runs every one of the 64 scenes, both ways, on the model and on the
disk. A name never holds a third file it didn't find there, and nothing is deleted unless the other file it stands for
is under the name. A copy or backup is deleted only when its fingerprint is the one the job recorded (the original's or the checked copy's); a copy never checked (cut short) has none, and is deleted by its name, the job's own, only while the original is under the file's name.

**At the start**, an MP4 job: `Queued` or `Checking` is `Failed` / `Interrupted`; `Writing` or `Verifying` with the
original under the name has its copy deleted (`Failed` / `Restored`, the file never changed; a copy an ffmpeg still holds is waited for up to 30 seconds, then left and deleted at a later start), with anything else under
the name `NeedsAttention` and nothing deleted; `Swapping` is finished when the checked copy is under the name (its
fingerprint, then ffprobe; the backup deleted, the write recorded) and put back otherwise; `Restoring` is put back
again; `Recording`, `Refreshing` or `NeedsAttention` with its write checked is finished as for MKV (the file compared
with `FileAfter` first, `Superseded` when it changed); `NeedsAttention` with a `.tnbak` is put back once more. A job
that ended with its copy or backup still beside the file has it deleted when the name holds the file the job
ended with. Once a later job is on the file, an ended job's files still go when their names are its own (since
0.12.16 they carry its id): the unchecked copy by the rule above, the others by fingerprint only (the name may hold the
later job's file), unless another job names the same files; a job from before 0.12.16, whose names any job could have
given, leaves them then. **Keep the file as it is now** on an MP4 job deletes the copy and the backup only while the name holds a
file (`FileMissing` otherwise).

While an MP4 job reads the original, copies or checks, `GET /TrackNames/Jobs/{jobId}` carries `Percent`,
`RemainingSeconds` and `EstimatedSeconds`; the dialog shows the step ("Reading the file through before the copy… 12 %",
"Copying the file with the new names… 42 % (about 3 minutes left)"), and follows the job for 5 minutes plus twice the
estimate before it gives up. The estimate (`Mp4Tools.Estimate`) is four passes over the file (the original read, the
copy's read and write, the copy read; six with the index first) at 100 to 200 MB/s: a 22.5 GB film about 8 to 15
minutes (a cold read of 14.2 GB from a USB disk took 123 s, 118 MB/s).

Why the read of the original: ffprobe's header frame count (`nb_frames`, the `stts` total) and the packets ffmpeg
reads differ whenever the demuxer doesn't return every sample: samples outside the edit list are dropped (a trimmed
start or end, several edits; a copy of such a file loses them for good, and with several edits gets mangled times),
and uncompressed audio whose `stts` is one entry of 1 is read in chunks. AC-3 and E-AC-3 (also MPEG-1 video, VC-1,
VP8, VP9; MP2 and MP3 in old QuickTime sound descriptions) go through ffmpeg's parser (`mov_finalize_stsd_codec` sets
`need_parsing` to `AVSTREAM_PARSE_FULL`), so their packets are the stream's own frames, not the container's samples:
when a file's samples aren't single frames (Malignant: `stsz` one size of 1536 bytes for frames of other sizes, `stts`
as many, no edit list, so its headers look whole), the read has fewer packets than the index has samples, and its copy
stores the frames, not the samples. `Mp4Tables.RelabelFirstAudio` makes such a file (448 kb/s frames of 1792 bytes
labelled as 145 samples of 1536: 125 packets read). Constant-size samples alone (CBR AC3 and
E-AC3, `stsz` with one sample size) are read one by one, and their copy keeps them one sample each with the same
sizes and bytes; only the last sample's `stts` delta is written as the others. So the check compares like with like:
the original's packets against its own index (refused before anything is copied), then the copy's packets and bytes
against the original's, both read the same way.

## API

| Route | Who | What |
| --- | --- | --- |
| `GET /TrackNames/AdminScript` | anyone | The Dashboard page's module (the MVID as its ETag). |
| `GET /TrackNames/ClientScript` | anyone | The web client's script: the item menu's entry and the rename dialog (the MVID as its ETag). |
| `POST /TrackNames/Diagnostics/ClientHealth` | signed-in users | The web client's missing jellyfin-web elements (204; at most the kit's report size), listed in Diagnostics' `ClientHealth` while `ReportWebAnchorProblems` is on. |
| `GET /TrackNames/Admin/Diagnostics` | administrators | The health: the kit's body (`PluginVersion`, `KitVersion`, `Abi`, …), `Settings` (`AnthropicApiKeySet`, `Model`, `AutoApply`, `CandidateScanSchedule`, `EnableWebUi`, `EnableContextMenu`), `ClientHealth`, `Candidates` (the store, the counts, the last scan), `Files` (MKVToolNix's version and folder, the file jobs by state, those that need attention, the last one) and `Overrides` (the decorator: active (registered and in use) or why not, registered, in use, saves, rewritten, errors; the store; the counts of items, applied, stale and orphaned names; the checks and moves waiting; the last pass). |
| `GET /TrackNames/Admin/Settings` | administrators | The settings, the key only as `AnthropicApiKeySet`. |
| `POST /TrackNames/Admin/Settings` | administrators | Changes the settings (at most 64 KB). |
| `GET /TrackNames/Candidates?startIndex=&limit=` | administrators | A page of the candidates (`limit` 1 to 500, 100 by default), highest score first, then the newest item, each with its tracks and their reasons; with `TotalRecordCount`, `DismissedCount`, `ScanRunning` and `LastScan`. A track named since the scan (a name kept in Jellyfin and shown, so not a stale one) is left out, and an item with none left; an item with some left takes their highest score and is sorted again; `candidates.json` keeps them, so a reset lists the track again. |
| `POST /TrackNames/Candidates/{itemId}/Dismiss` | administrators | Marks an item "Not a commentary" (404 when it isn't on the list; `AlreadyDismissed` on a second time). |
| `POST /TrackNames/Candidates/Dismiss` | administrators | Marks several: `{ "ItemIds": [...] }`, 1 to 500 ids (else 400); answers each found item's dismissal and the `NotFound` ids. |
| `GET /TrackNames/Candidates/Dismissed?startIndex=&limit=` | administrators | A page of the dismissed items (`limit` 1 to 500), latest first, with who, when and the file. |
| `DELETE /TrackNames/Candidates/{itemId}/Dismiss` | administrators | Takes a dismissal back (204; 404 when the item isn't dismissed); the next scan can list it again. Its history entry undoes the dismissal's (above). |
| `GET /TrackNames/Items/Menu?ids=` | administrators | What the item menu's entry needs: `EnableContextMenu`, `NamePattern`, and for each id (comma-separated, with or without dashes, 0 to 100, else 400) `Eligible` and `AudioTracks`, or `Code` (`NotFound`, `NotVideo`, `NoFile`, `Shortcut`, `NoAudio`) and `Reason`. Reads Jellyfin's database only. |
| `GET /TrackNames/Items/{itemId}/Tracks` | administrators | A video's audio tracks: position, stream index, codec, channels, language, bit rate, the stored `Title`, the file's `FileTitle`, and a kept name's `Name`, `Kind`, `State`, `StaleReason`, `StaleDetail`, who and when (a kept track the file no longer has with `InFile: false`); and `FileWrite`, what writing the file could do (above). 404 for no video. |
| `POST /TrackNames/Items/{itemId}/Tracks` | administrators | Names tracks: `{ "Tracks": [ { "AudioPosition": 2, "Name": "...", "Kind": "commentary", "Target": "jellyfin" } ] }` (at most 64 KB). Every entry is checked before anything is saved (a 400 that names the track); all entries go to one `Target` (`jellyfin` or `file`, else 400); an empty name is no change. Answers the tracks as saved (200), or for `file` 202 with the started `FileJob` (409 `JobRunning` or a check's reason code). |
| `GET /TrackNames/Jobs?itemId=` | administrators | The file jobs, newest first, of one item when `itemId` is given. |
| `GET /TrackNames/Jobs/{jobId}` | administrators | A file job: its `Container`, state, outcome (`Superseded` too), message, refusals, tracks, `Written` (the names are in the file), `BackupKept` (a backup to put back), and for an MP4 job copying or checking `Percent`, `RemainingSeconds` and `EstimatedSeconds` (404 for no job). |
| `POST /TrackNames/Jobs/{jobId}/Restore` | administrators | Tries a `NeedsAttention` job's restore again; answers the job (404 for no job; 409 `NotNeedsAttention`, `NamesInFile` for a job whose write checked out, `NoBackup`). |
| `POST /TrackNames/Jobs/{jobId}/Finish` | administrators | Records a `NeedsAttention` job whose write checked out: its leftover backup deleted, the write recorded and shown (or `Superseded`); answers the job, ended or still needing attention (404; 409 `NotNeedsAttention`, `NotWritten`). |
| `POST /TrackNames/Jobs/{jobId}/Keep` | administrators | Keeps the file as it is now: the job `Failed` / `BackupDiscarded` and its backup deleted, or, for a job whose write checked out, the write recorded as written; answers the job (404; 409 `NotNeedsAttention`). |
| `DELETE /TrackNames/Items/{itemId}/Tracks/{audioPosition}` | administrators | Resets a track to the file's own name (204; 404 when it has no kept name; 409 `JobRunning`). |
| `GET /TrackNames/History?startIndex=&limit=&itemId=` | administrators | A page of the history (`limit` 1 to 500, 100 by default), newest first, of one item when `itemId` is given; each entry with `Undoable`, `UndoOf` and `UndoneBy`. 503 when `history.json` can't be read. |
| `POST /TrackNames/History/{entryId}/Undo` | administrators | Undoes an entry (above): 200 with the undo's own entry; 404 for no entry; 409 with a `code` when it can't be undone. A `file` entry is undone in the file (it waits for the write). |

Every controller has the kit's `[KitAbiGate]` and `[PluginExceptionFilter]`; on Jellyfin 10.11 the 12 build is inert.

## Installing, upgrading and going back

The user README has the short version. Paths are Jellyfin's Windows defaults (`C:\ProgramData\Jellyfin\Server`); on
Linux the data folder is usually `/var/lib/jellyfin`. The plugin folder is `Track Names_<version>` (`Track Names_1.0.0.0`);
keep only one. A server that ran a development build has a `Track Rename_0.12.<n>.0` folder with the same GUID: delete
it before the first start with Track Names, or Jellyfin loads both (it cleans old versions up by name, not by GUID), and
move its data aside (`data\trackrename`, `plugins\configurations\Jellyfin.Plugin.TrackRename.xml`) or rename them to
`data\tracknames` and `Jellyfin.Plugin.TrackNames.xml` to keep it.

1. **Stop Jellyfin** (it locks plugin DLLs). Jellyfin's own backups leave plugin data out: for an upgrade, copy
   `data\tracknames` and `plugins\configurations\Jellyfin.Plugin.TrackNames.xml` aside. Don't stop it while a file
   write runs (the History tab and `GET /TrackNames/Jobs` show one); a stop in the middle is safe, but the next start
   finishes or puts the file back first.
2. **Install**: from the catalog, or extract the release zip into `plugins\Track Names_<version>`, deleting an older
   Track Names folder. From a clone, `scripts\Install-RealServer.ps1 -Plugin TrackNames -Version 1.0.0` (first with
   `-WhatIf`) builds the tag in Release in a temporary worktree, takes a cold backup and installs the folder checked by
   SHA-256, removing any other folder with the plugin's GUID, a `Track Rename_*` one too ([scripts/README.md, "Install-RealServer.ps1"](../../scripts/README.md#install-realserverps1)).
3. **Start Jellyfin**, reload every web client tab with **Ctrl+F5**, and check as an administrator: Plugins lists Track
   Names at the new version, Active; the log has `Loaded plugin: "Track Names" "<version>"` and no error from
   `Jellyfin.Plugin.TrackNames`; the page opens from the Dashboard's menu; a video's menu has **Rename audio tracks…**,
   and its dialog names the MKVToolNix version it found for an MKV.

**To go back or remove it**: stop Jellyfin, delete `plugins\Track Names_<version>` (to go back, copy the earlier folder
back from the backup), and to remove it also delete or move aside `data\tracknames` and the settings file; start
Jellyfin and reload the web client. *Uninstall* on the Plugins page, then a restart, leaves the data and settings for a
later install. Names written into files stay in the files; names kept in Jellyfin stay in its stream rows until it
reads the file again (a Replace all metadata refresh, a changed file), which brings back the file's own names.

## Building and testing

```powershell
dotnet build plugins/TrackNames/Jellyfin.Plugin.TrackNames -c Release -p:JellyfinTarget=12
dotnet test plugins/TrackNames/tests/Jellyfin.Plugin.TrackNames.Tests -c Release -p:JellyfinTarget=12
```

Without `-p:JellyfinTarget=12` both say they are skipped and build nothing. The tests cover the defaults, the key's
write-only rule (JSON, the settings file, Jellyfin's own save, the service, the API answers and the log), each value a
save refuses (the folder in every spelling), Jellyfin's own save with values its rules refuse, every setting copied,
compared, shown and saved alone from settings that aren't the defaults (by reflection, so a new setting is covered or
fails), both saves one at a time, the registrator on both lines, the kit's API and boundary checks, and the page in the kit's fake page
(`Web/admin.test.mjs`): the tabs, Settings, and the Candidates tab (a row's title, episode, version, tracks, reasons and
score; values as text and names isolated; paging; the selection, the bulk question and its answer; Not a commentary
with Undo and a 404; Rename… through the hook and the list read again; Open and its notices without the hook; Run the
check now, its progress, a check already running, no task and a refused start; the empty and error states; Dismissed
and its Undo) and the History tab (the columns, who, Undo, a 409 next to its row, a 404, the item filter, paging, the
empty and error states), and across them: a tab read again when shown again, user names for each opening and for an id
not known yet, the focus after Undo on its row, a poll refused for good, a check started elsewhere, an emptied last
page, and the bulk button off while it sends. The tests that use `Plugin.Instance` run one class at a time (`PluginInstanceCollection`):
Jellyfin's `BasePlugin` loads its configuration lazily, and a save in one class raced a read in another. For the candidates: the reader (positions after external streams, versions, no audio), the
fingerprints, the name rules and the scores on real-world names, the probe (its arguments, its output, the timeout and
the cap of 2), the store (the kit's conformance suite and the dismissals), the scan (only candidates probed, probes
reused, cancel, read errors, one at a time), the schedule and task, and the API. For the kept names: every branch of
the rules (the sibling swap stays stale), the store (the conformance suite, the queue and its one write for every change
waiting, an unreadable or locked file), the decorator (no window, untouched items, never throws, the titles put back
after a failure, the lock across the save, logged once), a rename that meets a save of the file, a touched file kept by
its sample and a remux of the same size gone stale, a disc folder, the fallback, moves, copies (and a move two records
could claim), orphans and the passes, the registration (a type, an instance, a factory or scoped one left alone,
another plugin's registered after it, the switch, the library never resolved), the name rules, shortcuts and the API.
For the history: the store (the conformance suite, pruning), every kind recorded (and nothing for a rename that changes
nothing, a system entry only after its write), Undo of each kind and each refusal (a later rename, a reset, a stale
name, another track, a dismissal given again), undo of an undo, and the API (paging, the filter, administrators only).
For the file check: the containers, the path's form and its normal form, the library folder, a junction on the way
and a library folder that is one, read-only, missing and outside files, a real hard link, a file another program has
open, playback and transcodes (one without a playing item too), MKVToolNix (the setting alone, the install folders in
order, one program alone, the version kept per file, no answer, a version still coming), the space, a failing check,
and `FileWrite` in the API. For Undo also: a changed track under an earlier name (stale, never written), the reset of
a stale name, a change between the check and the save, two undos at once, and the order of the list.
For the MKV writer (`Files/Mkv/`): mkvmerge's and ffprobe's answers (UIDs past 2^53, tags, a file it can't read),
the match (count, order, codec, language, title, the TITLE tag), mkvpropedit's arguments for each flag change, and the
backup (head, tail, the guards, a restore refused for other clusters or other backup files). For the file jobs
(`Jobs/FileJobRunnerTests`, with `FakeMkvToolNix`, a model of mkvpropedit and mkvmerge per file): a write recorded
with its history entry and the kept name let go, the watcher told, the backup gone; the commentary flag set or not;
`NoChange`; `TitleTag`, `TracksDiffer` and `NotMatroska`; the check run again right before the write (the file made
read-only during ffprobe); playing, hard-linked, MP4 and a second job; each way a write fails (exit 2, a timeout, a
write that does nothing, a file mkvmerge can't read after) put back byte for byte; a restore refused
(`NeedsAttention`); `WrittenNotShownYet`; undo and redo, and each undo refusal; one job at a time in order; every
state at a restart (interrupted, finished, put back, not recorded twice); and the store's pruning.
`Jobs/FileJobRecoveryTests` and `Jobs/FileJobSettlingTests`: a restore while a player reads the file or another writer
holds it, its tries, a file or a backup gone, states that can't be saved, a power cut's lost state, settling; a
checked write never put back (its leftover backup held open, its recording failing) and settled by Finish recording or
Keep; a restored file not a changed file for Jellyfin (right away, at a start, asked for); an older write finished at
a later start without its names over a later write's (`Superseded`); Jellyfin's `ItemUpdated` inside the update not
waiting on the item's lock; one history line for a job ended twice; and the streaming restore at its byte boundaries on
a 10 MB file (`TR_RESTORE_BOUNDARY_ATTEMPTS`, 50). A file another program holds is held open on Windows; on Linux, where
an open file stops no one, its write permission (or its folder's) is taken away instead (`Jobs/Blocks`), and those
tests are skipped when they run as root. Its two `KillHost` phases run only when an outside script sets
`TR_KILLHOST_DIR` and kills the test host during the restore.
`Jobs/MkvWriterIntegrationTests` runs the real tools on files each test makes in its own temporary folder (with ffmpeg,
and with mkvmerge with a cover attached): a write and its undo read by mkvmerge, ffprobe and the stored rows, the cover
kept, a 200-character Unicode name, the TITLE tag refused with the file unchanged, an MP4 and an MPEG transport stream
named `.mkv` refused as `NotMatroska` (no mkvpropedit run on them), and mkvpropedit killed mid-write
again and again (each file written or put back byte for byte), during a job and before a restart; a file of about
10 MB (over the 4 MiB tail) killed mid-write both ways (a 1,400-character name over short ones, and short ones over it),
during a job and before a restart, a restore cut off part way then a restart, and a player holding the file open during a killed write. They skip without
MKVToolNix (`TR_MKVTOOLNIX`, else its install folder) or ffmpeg and ffprobe (`TR_FFMPEG_DIR`, else Jellyfin's folder
on Windows, `/usr/lib/jellyfin-ffmpeg` or `/usr/bin` on Linux); `TR_KILL_ATTEMPTS` (25), `TR_RESTART_ATTEMPTS` (15),
`TR_LARGE_KILL_ATTEMPTS` (6 each way), `TR_LARGE_RESTART_ATTEMPTS` (4 each way), `TR_LARGE_RESTORE_ATTEMPTS` (4) and
`TR_READER_ATTEMPTS` (8) set how many kills. They never touch a file they didn't make.
For the MP4 writer (`Files/Mp4/`): the box layout (the index first or last, fragmented, a 64-bit size, a box past the
end) and the fingerprint, ffprobe's answer, the refusals (`tmcd` and other data tracks, the chapter track kept, an
unknown or encrypted codec), the copy's arguments (every named track named again, the flag only when it changes,
`+faststart` only for an index first, the brand), the comparison of the copy, the original's read against its index
(`Mp4SampleLayout`), the copy's read against the original's (packets and bytes), ffmpeg's statistics, the space and the
time limits, the ignore rule, and `Mp4SwapTests`: every one of the 64 scenes of the three names, to the copy and to the
original, on the model and on the disk, and a step that fails part way followed by the step for the names as they
are. `Files/Mp4/Mp4BoxRulesTests`: the boxes known kept and not, the copy's box check, side data, colours and field
order compared, the Dolby Vision cases, and each job's own names (and the ones before 0.12.16) for its copy and
backup. `Candidates/ChildProcessesTests`: a started program bound to the server's job object on Windows.
`Jobs/Mp4WriterTests` (with `FakeFfmpeg`, a model of ffmpeg and ffprobe over
`SyntheticMp4` files whose `moov` holds ffprobe's answer): a write with its history line and Jellyfin's rows, an undo
by another copy, each refusal (a track read other than its index stores it, a file ffmpeg can't read through: no
copy; a file ffprobe reads as `mpegts`: nothing read or copied), the space checked again before the copy (and the copy itself not counted after it), ffmpeg failing, hanging, stalling or making a copy that doesn't match
(deleted, the original untouched), a swap that fails (put back), a put-back that fails (`NeedsAttention`, the `.tnbak`
blocking other writes, settled by Restore or Keep), the progress of both reads and the copy, and the estimate. `Jobs/Mp4RecoveryTests`: the worker frozen at each of 12 points (as a killed process leaves its files and
its saved state), then the next start: the original byte for byte or the checked copy, nothing beside it, one history
line, and a second start changing nothing; a written job whose file changed since is `Superseded`; a job kept as it is
(`BackupDiscarded`) never deleting a later job's backup at the next start; a backup that isn't the one recorded never
deleted; a copy still held at the next start waited for, or left and deleted at the start after, also once a later job
was refused over it; an ended job's backup deleted by its own name with a later job on the file, but not by a name
from before 0.12.16; and what the copy couldn't keep of the original's attributes said in the job and the history line.
`Jobs/Mp4WriterIntegrationTests` runs Jellyfin's ffmpeg and ffprobe (`TR_FFMPEG_DIR`) on files each test makes: a write
and its undo read back by ffprobe (names, dispositions, chapters, the cover, packets), an M4V, the index first, a
`tmcd` track refused, files ffmpeg reads other than their index stores them refused before any copy (an AAC track
trimmed by its edit list, PCM read in chunks, AC-3 stored in samples that aren't its frames as in Malignant), an MPEG
transport stream named `.mp4` or `.m4v` refused as `NotMp4` with no ffmpeg run, CBR AC3 and E-AC3 written, ffmpeg killed part way through the copy again and again (the original untouched), and the time
limit. `Jobs/Mp4KeptOrRefusedTests` (real tools too): every sample entry and box counted as kept, kept by a real write
(H.264, `avc3`, HEVC as `hvc1` and `hev1`, MPEG-4, AV1 and VP9 video with `colr`, `mdcv`, `clli` and `fiel` added; AAC,
AC-3, E-AC-3, Opus and FLAC audio, each audio entry's `btrt` and AAC's and Opus's `roll` group; a mov_text subtitle),
Dolby Vision 8.1 and 8.4 (`hvc1`, `dvh1`, `dvhe`), 8.6 (`hvc1`, `dvh1`), 7.6 (`hvc1`, `hev1`, `dvhe`) and 5 (`dvh1`, `dvhe`) kept byte for
byte, and 8.1 without its colours, 8.1, 8.4 and 7.6 in full range, 8.1 with the constant-luminance matrix, 8.2 and 5 in
an `hvc1` entry refused before the read; HDR metadata and a rotation kept; the iTunes items ffmpeg writes kept; each
DASH role it writes back kept, and other roles and sample groups (`rap `, `sync`, `tele`, `roll` on video) refused by
name before the read; and XMP, an `Xtra` box, iTunes items it drops (`rtng`, `cnID`, `tmpo`, a `----` item), a channel
layout, an `.mp3` entry, 360° video, a location, GoPro data, a `uuid` box, a `folw` track link, a CENC-encrypted file
and a QuickTime movie named `.mp4` refused before the read in words, the file byte for byte; the encoder tag replaced by
ffmpeg's and said in the dialog's data and the history line; and a file changed during the read through (refused,
nothing copied) or during the copy (refused before the swap, the copy deleted).
`Jobs/Mp4KillHostTests`' two phases run only from an outside script that sets `TR_KILLHOST_DIR` and kills the test
host alone (as a crash would) at a random moment of the write; its ffmpeg must end with it (the script looks), and the
next start must leave the original byte for byte or the checked copy, and no copy or backup beside it.
For the web client (`Web/ClientScriptTests.cs`): the files in order, node's check, the kit's ClientScript checks, the
anchors, the anonymous route, the index.html tag on and off, the health reports, the codes the dialog knows, and
`Web/rename.test.mjs` in the kit's fake page: where the entry is and isn't (TV, the bulk menu, a viewer, the setting
off, the details page, the batches), the dialog's rows, Commentary with several patterns, the preview, the save's
requests and toast, a kind without a name, a name too long, set-aside and gone names, a 400 at its track, 409 and 503
at the top, a failed reset, a failed load, where to save (MKV, MP4, other, a disc folder, a .strm), names as text, the
keys, a double click and held keys on Save and Back, nothing closing it while it saves (and a toast when Back closed it
anyway), the file's own name typed, the preview's old names, Commentary against Reset, a reset's 404, matching by
`StreamIndex` when an external subtitle shifts the indexes, batches of 100 items at most, and the Dashboard page's
`openRenameDialog` (an administrator's dialog and `onClose` once; nothing for a viewer, the TV layout or a bad id), and
the file path: **Also in the file** for an MKV and greyed out with the reasons, a write followed to its toast, a write
put back with why, and a job that can't be read; for an MP4 the time and the space, `NotEnoughSpace`, the preview's
note, and the copy's and the check's progress with the time left. `Api/TrackNamesApiTests` covers `Items/Menu`.

In a sandbox of a Jellyfin 12.4:

```powershell
./scripts/dev-server.ps1 -Name tr -Port 8123 -Plugins TrackNames -Community None -Background
```

The rename dialog's webchecks need a "Track Names" movie library holding Gladiator Test (2000) (an MKV with three
audio tracks), Three Tracks MP4 (2020) and Shortcut Movie (2019) (a .strm), and for the layout check Six Tracks (2023)
(an MKV with six audio tracks and an external `.srt`, generated with ffmpeg); see `scripts/README.md`:

```powershell
node scripts/webcheck.mjs --sandbox tr --steps tracknames-rename.json --fail-on-exception
node scripts/webcheck.mjs --sandbox tr --steps tracknames-rename-viewer.json --fail-on-exception
node scripts/webcheck.mjs --sandbox tr --steps tracknames-rename-layout.json --fail-on-exception
node scripts/webcheck.mjs --sandbox tr --steps tracknames-admin.json --fail-on-exception
node scripts/webcheck.mjs --sandbox tr --steps tracknames-file-write.json --fail-on-exception
node scripts/webcheck.mjs --sandbox tr --steps tracknames-file-write-mp4.json --fail-on-exception
node scripts/webcheck.mjs --sandbox tr --steps tracknames-chapter-images.json --fail-on-exception
```

`tracknames-file-write.json` writes into the sandbox's copy of Gladiator Test (2000) and back, so it needs MKVToolNix
and a library of copies made for the sandbox, never real media; it also needs Hard Linked (2006), an MKV with a second
hard link outside the library (`New-Item -ItemType HardLink`). It writes a name with **Also in the file**, follows the
write to its toast, checks that Jellyfin shows the file's new name with no kept name left, runs a Replace all metadata
refresh (seen by a marker in the overview it clears) and checks the name stays, undoes the write from the History tab,
and opens the dialog while the item is reported playing and on the hard-linked file to see the refusals.

`tracknames-file-write-mp4.json` does the same on the sandbox's copy of Chaptered MP4 (2017) (three audio tracks, a
named subtitle, chapters, a cover), with its trickplay and chapter images made first: they must be the same after the
write, after a Replace all metadata refresh and after the undo; a library scan after the write must leave the library's
items as they were (no item for a `.tntmp` or `.tnbak`). It ends on Too Big MP4 (2016), a small MP4 made larger than
the drive's free space by a sparse `free` box, which the dialog refuses with `NotEnoughSpace`. `scripts/README.md` has
the ffmpeg commands for both files.

`tracknames-chapter-images.json` checks the chapter images through file writes in the case where Jellyfin drops them
unless `ChapterImages` renames them: chapter image extraction on for the library and **Extract chapter images during
the library scan** off. Through the API it writes a name into Chaptered MKV (2018) and Chaptered MP4 (2017), runs Replace all
metadata, undoes the write, and runs Replace all metadata again; after each step the chapters must have the same image
tags, each served. It needs MKVToolNix and chapter images made for both files first.

`tracknames-admin.json` (the Dashboard page; it also needs Distinct MKV (2022)) runs the check from the Candidates
tab, dismisses an item and takes it back from Dismissed, asks the bulk question and cancels it, renames through
**Rename…** (the web client's dialog), and finds and undoes the rename on the History tab, with a 409 next to a row on
the way.

**The release checks** (1.0.0's exit check): the 12 build of the solution; the plugin's tests and `tests/Repo.Tests` on
12 and on 10.11 (where the plugin's say they are skipped), with `TR_FFMPEG_DIR` set to Jellyfin's ffmpeg folder and
MKVToolNix installed so the real-tool tests run; the six webchecks above in a sandbox with File Transformation and
Plugin Pages; and a fresh sandbox given the release zip (`scripts/Package-Release.ps1 -Plugin TrackNames -JellyfinTarget
12`, extracted into the sandbox's `plugins\Track Names_1.0.0.0` as a user would, never the dev build): the page opens,
a name kept in Jellyfin, an MKV write and its undo, an MP4 write and its undo, then a restart of the sandbox with the
History as it was. Linux isn't part of them yet.
