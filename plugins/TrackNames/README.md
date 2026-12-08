# Track Names

Track Names gives your audio tracks real names. Many files call every audio track something like "ENG - DOLBY", so a
director's commentary looks just like the film's own sound in the player's track menu. Track Names finds those tracks
and lets you name them, for example "Commentary with Ridley Scott", in Jellyfin and, if you like, in the file itself.
It is for server admins: other users simply see the better names.

## Features

- **Rename audio tracks…** on a movie's, episode's or other video's menu: type a name, or press **Commentary**, and
  see every change before it is saved.
- Names kept in Jellyfin, so every app shows them, the player's audio menu too. The file isn't changed, and Jellyfin
  keeps the names through library scans, refreshes, **Replace all metadata** and restarts.
- Or names written into the file itself, for MKV, MP4 and M4V files, so other players and servers see them too. Every
  write is checked, and the file is put back exactly as it was if anything doesn't check out.
- A weekly check that finds audio tracks that look like an unnamed commentary, an audio description or an isolated
  score, listed on the plugin's page with why and how likely.
- A history of every change, kept for a year, with **Undo**.
- Planned for a later version: looking up who is on a commentary track (AI research), with a review list.

## Installing

Track Names needs Jellyfin 12.4 or later. There is no version for Jellyfin 10.11.

1. In Jellyfin, go to **Dashboard -> Plugins -> Repositories** and add
   `https://raw.githubusercontent.com/spooneyryan/jellyfin-plugins/main/manifest.json`.
2. Open **Catalog**, find **Track Names** and install it.
3. Restart the server, then reload the web client with **Ctrl+F5**.

That is all you need for names kept in Jellyfin, and for writing names into MP4 files: Track Names uses the ffmpeg and
ffprobe that come with Jellyfin.

### MKVToolNix, for writing names into MKV files

To write a name into an MKV file, Track Names uses MKVToolNix's `mkvpropedit` and `mkvmerge`. They are free; install
them on the Jellyfin server yourself:

- **Windows**: download the installer from [mkvtoolnix.download](https://mkvtoolnix.download/downloads.html#windows)
  and install it in its usual folder, `C:\Program Files\MKVToolNix`. Track Names finds it there.
- **Linux**: install the `mkvtoolnix` package, for example `sudo apt install mkvtoolnix` on Debian and Ubuntu or
  `sudo dnf install mkvtoolnix` on Fedora. Track Names finds it in `/usr/bin` or `/usr/local/bin`.
- **Docker**: MKVToolNix has to be inside Jellyfin's container. Build your own image on top of the one you use and
  install it there (`apt-get install -y mkvtoolnix` on a Debian-based image); Track Names finds it in `/usr/bin`.

If you installed it somewhere else, put the folder that holds `mkvpropedit` in the **MKVToolNix folder** setting. Track
Names never looks for it on the PATH. The rename dialog says which version it found.

## Using it

### Renaming a video's audio tracks

As an admin, open a video's **⋮** menu (on its card or list row, by a right-click, or **More** on its page) and choose
**Rename audio tracks…**. The entry isn't on the TV layout, nor for a .strm file or another item without a file of its
own. Users who aren't admins never see it.

The dialog lists the file's audio tracks: what Jellyfin shows for each now, its language, format and channels, and,
once Track Names has named it, the name the file itself gives it. Then:

- Type a new name in a track's box, or press **Commentary** to fill in the commentary name from the settings. A box
  left empty leaves the track as it is.
- If you like, choose what kind of track it is: commentary, audio description or isolated score.
- **Reset** gives a track back the file's own name.
- **Save** first shows each change, the old name and the new one; **Save changes** applies them.

**Where to save** decides where the names go:

- **In Jellyfin only** (the default) changes what Jellyfin shows. The file isn't touched.
- **Also in the file** writes the names into the file as well, so they go wherever the file goes. For a commentary the
  file's commentary flag is set too, which Plex, Kodi and mpv read (the **Set the commentary flag** setting). The
  dialog follows the write until it ends and says how it went. An MP4 takes a while; see
  [Writing into an MP4 file](#writing-into-an-mp4-file).

If a file was replaced since a track was named and Track Names can't tell for certain which track the name was for,
the dialog shows the name as set aside, with the reason. **Use this name again** puts it back; **Reset** forgets it.

### The Track Names page

Open it from **Track Names** in the Dashboard's menu, or **Dashboard -> Plugins -> Track Names**. It has four tabs:

- **Candidates**: the videos whose audio tracks look like an unnamed commentary, the likeliest first, with what each
  track is called now, why it looks unnamed and a score. **Rename…** opens the same rename dialog; once a track has a
  name it leaves the list. **Not a commentary** takes an item off the list for good (with **Undo**), one at a time or
  several ticked together. **Run the check now** runs the check at once; **Dismissed** lists the items you took off.
- **Review**: empty for now. It will hold the names the planned AI research proposes.
- **History**: every change, newest first: when, who, the item, the track, the old and the new name, and whether it
  was made in Jellyfin or in the file. **Undo** puts a change back. **Only this item** shows one item's changes.
- **Settings**: see [Settings](#settings).

### The check for unnamed commentary tracks

The scheduled task **Track Names: Find unnamed commentary tracks** looks through your movies, episodes, music videos
and home videos for audio tracks that are probably a commentary, an audio description or an isolated score but have
a name that says nothing, such as "ENG - DOLBY", "Stereo" or just "Commentary". A file's first audio track is never
listed. It reads what Jellyfin already knows, asks Jellyfin's ffprobe about the few files it finds, and never changes
a file. It runs every Sunday at 04:30 by default; you can make it daily or manual in the settings, change the time on
the Dashboard's **Scheduled Tasks** page, or run it from the Candidates tab.

## What it changes, and what it never touches

**In Jellyfin**: the names of the audio tracks you rename, in Jellyfin's own records of the file's tracks. A second
task, **Track Names: Re-apply track names**, checks every day that Jellyfin still shows them.

**In a file**, only when you choose **Also in the file** (or undo such a write):

- **MKV**: the track names, and the commentary flag, in the file's header, written in place with `mkvpropedit`. Nothing
  else in the file moves.
- **MP4 and M4V**: a new copy of the whole file with the new names, made with Jellyfin's ffmpeg without converting
  anything, checked, then swapped in under the file's name. The copy also gets ffmpeg's own "encoder" tag (`Lavf…`)
  in place of the file's; the dialog says so before you save, and the History says what it was before.

The file keeps its name and folder, and on Windows its creation date. Its modified date becomes the time of the write,
so backup programs see that the file changed. Jellyfin is told about the new names and the new date straight away, so
it doesn't read the whole file again: trickplay and chapter images, the overview and the rest of the metadata stay.
(Jellyfin names chapter images after the file's modified date, so Track Names renames them to go with the new one.)

**Never**: the video, the audio itself, subtitles, chapters, attachments and covers (they are copied as they are, and
an MP4's copy is compared with the original packet by packet before it is used); tracks you didn't rename; any file
you didn't ask it to write; and any file on a network share (on Linux, a network mount such as NFS or SMB).

**Its own files**: its settings in `plugins/configurations/Jellyfin.Plugin.TrackNames.xml` and its data in
`data/tracknames` (the kept names, the history, the check's findings and the file writes' records), both inside
Jellyfin's data folder (on Windows usually `C:\ProgramData\Jellyfin\Server`). Jellyfin's own backups leave them out:
copy that folder and file if you want them in yours.

## Files it won't write into

Before a write, Track Names checks the file, and the dialog says in plain words why **Also in the file** can't be chosen
now. Names can always be kept in Jellyfin instead. It doesn't write into a file:

- that isn't an MKV, MP4 or M4V file, or isn't one file at all: a .strm or other shortcut, a Blu-ray or DVD folder or a
  disc image;
- on a network share or mapped network drive, or on Linux in a network mount (NFS, SMB/CIFS, sshfs and the like, also
  one passed into a Docker container; Track Names reads Linux's list of mounts to tell, and writes into no file when it
  can't read it); outside every library folder, or reached through a junction or symbolic link, or whose library folder
  is missing (a drive that isn't mounted, say);
- that is read-only, has more than one hard link (a torrent client's seeding copy, say, which would change too), or is
  open in another program;
- while the video is playing or being converted for someone, or while an earlier write into it is running or needs
  your attention;
- that isn't there any more, or whose tracks aren't the ones Jellyfin knows (the file changed since Jellyfin last read
  it), or that was moved or taken out of the library between **Save** and the start of the write;
- that Jellyfin's ffprobe can't read (a damaged file, say);
- **MKV**: when MKVToolNix isn't found, or a track you rename has a TITLE tag of its own (some tools write one; players
  and Jellyfin would go on showing the tag, and Track Names doesn't change tags), or the parts of the file a write
  changes can't be copied aside first (so they could be put back);
- **MP4**: when Jellyfin's ffmpeg or ffprobe isn't found (Dashboard, Playback, Transcoding), its drive hasn't room for a
  copy (the file's size, 1 % more and 1 GB: a 30 GB film needs about 31.3 GB free), or a copy or backup from an earlier
  write still lies next to it.

A file is judged by what is inside, never by its name: an MPEG transport stream named `.mp4`, or an MP4 named `.mkv`, is
refused. Some of these are found only when the write starts (a damaged file, say); the write then stops before it
changes anything, and the dialog says why.

An MP4 is also refused when a copy made with ffmpeg wouldn't keep everything but the names:

- **Metadata ffmpeg doesn't copy**: XMP metadata (from Adobe programs and some cameras), Windows' file properties (an
  `Xtra` box), and iTunes tags ffmpeg can't write back, such as the content rating, store catalog ids, sort names,
  purchase data and the tempo. The title, artist, album, year, genre, comment, description, show, season, episode,
  cover and the other common tags are kept.
- **Anything else a copy isn't known to keep**: every part ("box") of the file is read before anything is copied, and a
  part ffmpeg isn't known to keep is refused and named, for example a channel layout, 360° video or spatial audio,
  a recording or GPS location, Samsung or GoPro camera data, other programs' data or links between tracks; also track
  roles and sample groups ffmpeg doesn't write back.
- **Dolby Vision that would be lost**: Dolby Vision is kept in profile 5 (in a `dvh1` or `dvhe` track), and in
  profiles 7.6, 8.1, 8.6 (PQ) and 8.4 (HLG) when the video is limited range with BT.2020 colours. Any other Dolby
  Vision file is refused before it is read through.
- **Encrypted files** (DRM from a streaming service), **QuickTime movies named `.mp4`**, **fragmented MP4s** (made for
  streaming in pieces), files with a **timecode or other data track**, and streams ffmpeg can't copy as they are.
- **Audio or video ffmpeg doesn't read the way the file stores it**: a track trimmed by the file's edit list, or
  uncompressed audio read in blocks. The file is read through first, and such a file is refused before anything is
  copied.

If the file changes while it is being read or copied (another program writes to it), the write is refused and nothing
is swapped in.

### Writing into an MP4 file

The copy is made next to the file, named `<film>.tntmp-<id>.mp4` (or `.m4v`), and while it is swapped in the original
waits beside it as `<film>.mp4.tnbak-<id>`. Jellyfin never adds either to the library, and both are gone when the
write ends.

**Time.** The whole file is read through, copied, and the copy read through again. On an ordinary hard disk that is
about 10 to 20 minutes for a 30 GB film and 2 to 4 minutes for a 5 GB episode; an SSD is quicker, a network drive
slower. The dialog says how long a file should take before you save, and shows the progress and the time left.

## Undo, and when something goes wrong

**Undo** on the History tab puts a change back, as long as nothing changed the track since: if it was renamed again,
reset, or its file changed, Undo says so and changes nothing. A name written into a file is undone in the file (for an
MP4 with another copy). Every undo is in the History too.

A write that doesn't check out is put back on its own: an MKV's changed parts are copied aside before the write and
written back byte for byte; an MP4's original is kept until its copy has checked out under the file's name. If
Jellyfin stops or the power goes in the middle of a write, the next start finishes it when the file checks out, or
puts the file back, and the History says which.

If a file can't be put back (another program holds it, or the disk is full), the write needs your attention: its backup
is kept, nothing else writes into that file, and the restore is tried again at every start. The History tab lists it
at the top with **Try the restore again** and **Keep the file as it is now**.

## Settings

Admins find these on the Track Names page's **Settings** tab. They are the same for every admin.

- **Rename audio tracks in the item menu** (on): the **Rename audio tracks…** entry.
- **Name for a commentary track** ("Commentary with {people}"): `{people}` stands for the people on the track; with
  none known the name is "Commentary".
- **Words of a generic track name**: a track whose name is only these words, such as "ENG - DOLBY", looks unnamed.
- **Look for unnamed commentary tracks** (weekly): weekly, daily, or only when run by hand.
- **Set the commentary flag** (on): a commentary written into a file also gets the file's commentary flag.
- **MKVToolNix folder** (empty): where `mkvpropedit` is, if not in its usual folder.
- **AI research**: settings for the planned AI research (an Anthropic API key, the model, searches per movie, a monthly
  spending cap, and applying confident proposals without review). Nothing in this version uses them, and you can
  leave them empty. A key you enter is kept in the settings file in plain text and never shown again.
- **Add Track Names to the web client** (on): off, the web client gets no script from Track Names, so there is no
  **Rename audio tracks…** entry and the Candidates tab's rows open the item's page instead. The page itself stays.
- **Report missing web client elements** (on): when a Jellyfin update moves something the entry needs, the web client
  tells the server, and the server's log says so.

## Questions and notes

- **Windows and Linux.** Track Names has been tested on Windows servers. It is written for Linux too (MKVToolNix from
  `/usr/bin`, Jellyfin's ffmpeg, a file's owner and permissions kept where Jellyfin may set them, and the job and the
  History say when they couldn't be, and files on a network mount refused). It loads on Jellyfin 12.4 on Linux (the
  repository's automatic check starts it there), but it hasn't been tried on a Linux server with real files yet.
- **Does a renamed track change anything else?** No. The same track plays, Jellyfin remembers the same audio choice,
  and direct play and conversion work as before. Only the name changes.
- **A file I replaced lost its names.** When a file is replaced and its tracks moved or changed, the file's own names
  show, and the kept name waits on the rename dialog as set aside. A file that was only moved, renamed or touched keeps
  its names.
- **Uninstalling** leaves the plugin's settings and data behind, so a reinstall finds them again. Names written into
  files stay in the files. Names kept in Jellyfin stay until Jellyfin next reads the file again (a refresh with
  **Replace all metadata**, say), which brings back the file's own names.
- **Don't use Disable** on the Plugins page to turn it off for a while; turn off **Add Track Names to the web client**
  instead, or uninstall it.
- Bugs and questions go to <https://github.com/spooneyryan/jellyfin-plugins/issues>.

## License

GPL-3.0, see the LICENSE file at the root of the repository.
