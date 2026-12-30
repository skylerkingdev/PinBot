# Library: design

Status (2026-12-21): all four build steps ("the list only", "files", "members' own tables", "playlist files") are
built and released. What each step does differently from this design is listed under "Build order". The library is
off on every server until a manager picks the curator's VPin.

A community's curator keeps their VPin's table collection, and the VPins of members who follow it get the same
tables, with the same backglasses, ROMs, script fixes and playlists, and keep them up to date by themselves. Made for
a small group of friends who play one curated collection.

## Rules

- **Off unless an admin turns it on.** Until an admin picks the curator's VPin, nothing of it does anything: the
  server's library service waits without working, its addresses answer 404, and no VPin scans, hashes or downloads.
- **Walled off from competitions.** Its own background service, tables and endpoints, every pass in its own
  `try/catch`, like the VPS catalog (`Vps/VpsCatalog.cs`). Its files live in a folder of their own with a size limit,
  so they can never fill the disk the database is on. Nothing it does, or fails to do, can stop or change
  competitions, results or leaderboards.
- **Separate from sharing.** It has its own commands and never posts in the updates or setups channels. What the
  library installs is never taken for a member's own change.
- **The community hosts its own files.** They are kept by the community's own server, on its own storage, and served
  only to its own paired VPins that follow the library. For communities that turn Library on, this replaces PinBot's
  "nothing is hosted" rule: the admin who turns it on is responsible for what their server keeps and sends. README,
  SECURITY.md, SERVER.md, DEPLOY-NAS.md and TABLE-UPDATES.md say so.
- **Followers trust their community's server for the library.** A `.vpx` and a `.vbs` are programs, and a VPin takes
  the curator's key from the server when it starts following. The curator's signature protects the files on their
  way and on the server's disk, but a server that is itself taken over could make followers install its own tables.
  This is a deliberate choice for simplicity (see [Trust](#trust)), it applies only to VPins that follow a library,
  and SECURITY.md says so. PinBot's own updates are unaffected: they still need the release key.
- **No assumed layout.** The library is the curator's folder tree, whatever its shape, placed under each follower's
  own tables folder; ROMs go wherever that follower's PinMAME looks for them. Custom layouts work.
- **Hobby software:** it reuses what PinBot has, and leaves out what isn't needed.

## Roles and commands

| Who | Command | What it does |
|---|---|---|
| Admin | `/pinbot-admin library curator:<VPin>` | Turns Library on with that VPin as the curator's. Answers with the setup step when the server has no library folder yet |
| Admin | `/pinbot-admin library off:True` | Turns it off everywhere; tables already copied stay where they are |
| Member | `/pinbot setup`, **Library** | Whether the VPin is up to date: "3 tables to get, 2 differ from the library". A dropdown to follow (automatic, or ask me first) or not; after stopping, the tables stay and become the member's own. Another one with the tables the member kept as their own, to take the library's version later |
| Member | `/pinbot setup`, **Volume** | How loud their tables are. An automatic follower who never chose gets the curator's level, for new tables only. The signed list says nothing about it |
| Member | `/pinbot setup`, **Visual Pinball** | Their VPX next to the curator's, and a button to update to that version ([VPIN.md](VPIN.md#updating-vpx)). Works without following the library |

- **Automatic** (the default): changes install by themselves while Visual Pinball is closed, followed by a short DM
  ("Added 2 tables, updated 1").
- **Manual:** a DM for each batch of changes, with **Install** and **Not now**, through the same offers as a
  member's own tables.

## What is in the library

**One library folder per VPin.** The agent knows several table folders (`Installations.TableDirs`, which can include
the folder VPX last opened). The library uses exactly one. PinBot finds it by itself when there is only one, when
only one has tables in it, or when exactly one is a table folder VPX itself is set to show. Otherwise the VPin's owner
is asked once, in Discord. On the curator's VPin it is what gets published; on a follower's it is where tables go.

Every table under the curator's library folder is in the library, except in a folder whose name starts with `_`, or
that holds a file named `nosync`; that folder and everything under it stay out.

| Part of a table | Files | On a follower's VPin |
|---|---|---|
| table | the `.vpx` | the same path under the follower's library folder |
| sidecars | next to it, same base name: `.directb2s`, `.vbs` | next to the table |
| view and options | its `.ini` | placed whole **only if the follower has none** (VPX writes this file itself). After that its settings travel one by one |
| table settings | views, table options and volume levels in that `.ini` | written into the follower's `.ini`, unless the member set their own (see "Table settings") |
| score display | its `.nix`: where VPX 10.9 shows the score display of a game with several displays | next to the table; never over one the member has. Pictures it names are not sent, and VPX shows the display without them |
| ROM | the ROM `.zip` the table uses, as the agent resolves it (script, aliases), and its parent's `.zip` when the curator has it | where the follower's PinMAME looks for that table's ROMs; never over a ROM the library didn't place |
| colour | altcolor and serum files for that ROM | where the follower's PinMAME looks for them |

Also in the library: playlist files (`*.multiball-playlist.json`) in the library folder, which Multiball shows as
playlists.

Never in it: NVRAM and anything else PinMAME writes, `VPinballX.ini`, alt sound (gigabytes; perhaps later),
Multiball's pictures and data, and every file not listed above.

The agent already works out each VPX setup's NVRAM folder and that a table-local `pinmame\roms` wins over the global
ROM folder (`Discovery/VpxSetups.cs`); it gains the same for ROM and colour folders. Where VPX has a PinMAME folder, PinBot
never creates a `pinmame` folder in a table's folder: on VPX 10.9 that would move the table's NVRAM. Where VPX has
none, a table can only run from a `pinmame` folder of its own, so a follower makes it. It also makes one for a new game
on a VPin that keeps all its ROMs that way (see "ROM and colour files").

## Trust

- The curator's VPin creates a **curator key** by itself the first time it is picked: ECDSA P-256, with the code that
  signs releases (`UpdateSigning`), kept on that VPin with Windows DPAPI.
- The **library list** names every file: its place (relative to the library folder, or its role for PinMAME's files),
  size and SHA-256, grouped by table. The curator signs the whole list together with a number that only goes up:
  `pinbot-library|<number>|<SHA-256 of the list>`.
- **A follower keeps the curator's public key and the highest number it has installed, on the VPin.** It installs
  only from a list signed by that key with a higher number, and only files whose size and hash match. A server can't
  replay an older list to bring back or remove tables.
- **The key comes from the server**, when a VPin starts following and when the curator's key changes (the curator's
  VPin was reinstalled, or the admin picked another); a key change sends the member a DM saying so. Nothing is
  confirmed on the VPin. Decided 2026-12-20 for simplicity: confirming on each VPin was the alternative that would
  also hold against a taken-over server.
- Places are checked on the follower: relative, no `..`, drive or stream names, not through a link out of the folder,
  and an extension allowed for the part. Anything else refuses the whole list.
- The server accepts uploads only from the curator's VPin and checks each file's hash and the list's signature, so it
  never stores what the list doesn't name.

## Publishing (curator's VPin)

- When the library folder changes (the agent's file watchers as a hint, then a scan of the folder; also at start and
  when idle), the VPin builds a new list after the 45-second wait table updates use. Hashes are cached by size and
  modification time, like the script cache; the first time, the whole collection is read once, at low priority.
- **It refuses to publish a list that suddenly lost much**: when the library folder can't be reached, or more than a
  fifth of the tables are gone, the curator gets a DM ("42 tables would be removed from everyone: publish?") and
  nothing changes until they confirm. An unplugged drive must never empty everyone's cabinet.
- It uploads the files the server doesn't have, in parts under the 30 MB request limit, continuing where it stopped,
  then publishes the signed list.
- The curator's own table updates, POVs and script fixes keep going through sharing as today.

## Server

- Files are kept by hash in the folder named by `PinBot__Library__Dir`: a new volume in `deploy/docker-compose.yml`,
  writable by the server. Servers already running get it by adding that volume once
  (DEPLOY-NAS.md); the updater does not change a server's compose file. Without it, the curator command explains the
  step and Library stays off.
- A size limit (a setting, with a default) and a floor of free disk space; an upload that would pass either is
  refused and the curator is told.
- Only the files of the current list are kept. Undo is the curator publishing again; each VPin keeps its own backups.
- The long-poll answer (`AgentCompetitionsResponse`) gains the library's number and this VPin's role, as `Setups` was
  added; 0 means off or not following. Read from memory, not the database, on each poll.
- `LibraryService` is registered always and waits, like `VpsCatalog`, until a curator is set.
- Tables: `library_list` (the current signed list), `library_follow` (which VPins follow, and what each last
  reported). Offers reuse `setup_install` with a new kind, for its DM, expiry and Undo.
- Endpoints under `/api/v1/agent/library/...` (list, upload in parts, download with ranges, report), which Tailscale
  already forwards; they require the VPin's credential and answer 404 while Library is off.

## Installing (follower's VPin)

- Library work runs in a task of its own with its own connection, **only while Visual Pinball is closed**; it stops when
  a table starts and continues afterwards where it stopped. PinBot still uses no disk or network during a game.
- **A file the VPin already has is adopted**: same place and same hash means nothing is downloaded. Most of a
  friend's first sync is this.
- Downloads are written next to their destination as `*.pinbot-tmp` (the same drive, so the swap is a rename),
  checked, then all of a table's files are swapped in together. Disk space is checked first.
- Replaced and removed files go to a `library-backups` folder on the same drive, kept for a limited time and size.
- **The PinBot window shows each table as it is placed**: `[library] 12 of 154: Attack from Mars (Bally 1995), 214 MB ·
  3.1 of 38 GB · 4.2 MB/s · about 2 h left`. The speed is the average of this pass. Files the VPin already had are not
  counted. The time left is said after three minutes of downloading. A table that only moved says "moved", and a
  removed one has a line too. The pass ends with what was downloaded and how fast. Nothing of this is stored.
- While tables keep arriving, the server hears of the new ones at most once a minute, not table by table. After a
  game the list goes at once, so a table that was just placed and played counts.
- **A table that moved** (same hashes, new place) is moved, never downloaded again.
- **A table taken out of the library** is removed from followers' VPins (to the backups). ROM and colour files are
  never removed: other tables may use them.
- The VPin records every file it placed or adopted, with its hash, and **only ever changes or removes those**.

### A table the member changed

A table follows the curator until the member changes it. Then it is theirs:

- When a change to a table arrives, the VPin hashes that table's `.vpx` and sidecars (not its `.ini`, which VPX
  writes). If any differs from what the library placed, or the file was there before with other content, the table
  is the member's own. No watching: it is checked only then.
- A member's own table is never changed by itself. The member gets a DM offering the curator's version, with
  **Install** and **Not now**, and Undo afterwards, as POVs and script fixes are offered today. Installing it makes
  the table follow the curator again, whole: a kept `.vbs` would otherwise override the new table's script.
- A script fix the member installed from a share (**Use this fix**) does not make the table theirs. The fix stays
  while the library's table is the one it was made for. When the curator's next version of that table arrives, or the
  member says yes to the library's version, the fix goes to the backups.
  - This holds only while the `.vbs` is exactly what PinBot wrote, and only when the fix was installed over no
    script, or over a script the library placed. A script the member wrote or edited is theirs, and so is its table;
    the same goes for a fix installed over a script of the member's own.
  - A table the curator moves or renames leaves the fix behind: the `.vbs` stays at the old place, and the table at
    its new place runs its own script.

### Competitions

Updates are not held during competitions, so a fix found in one reaches everyone at once. Two narrow guards:

- A ROM `.zip` is not replaced while its NVRAM is prepared for a competition on that VPin (`nvram.Owner`); it follows
  when the competition ends. Swapping it could reset the competition's scores.
- When a table is replaced or moved, what the agent remembered about that file (the ROM it was seen running) is
  cleared or moved with it.

PinBot treats each ROM revision as its own game, so an update that changes a table's ROM revision moves that VPin to
the new game. Script fixes shared through Discord are still not installed during a competition on that game.

## PinBot's own change detection

Each table file in the inventory gains an optional `FromLibrary` mark, set by the agent when the file matches what
the library placed. The server stores those as the table's known state and starts no question and no post for them
(`TableUpdates.RecordAsync`). Followers are never asked to share what they just received.

## Build order

1. **The list only.** The curator setting, the curator's key and signed list (the server stores only the list), the
   library folder, following, and the **Library** page of `/pinbot setup` showing "3 to get, 2 differ". Nothing is
   hosted and nothing is written to any VPin; it proves signing, trust, folders and adoption.
2. **Files.** The server's library folder and limits, uploads, downloads, installing whole tables, backups, moves and
   removals.
3. **Members' own tables** and their offers; manual mode; the competition guards.
4. Playlist files (Multiball shows them since its commits of 2026-12-20).

Each step is tested with fakes (replayed and older lists, bad places, a list that lost much, adoption, a table
starting mid-download), then between two real VPins.

### Step 1 as built

Built as designed, except:

- **Commands.** The member's part is the **Library** page of `/pinbot setup`; the manager's is `/pinbot-admin library`, with
  `curator:<VPin>` or `off:True`.
- **Following** covers every VPin the member paired, except the curator's own.
- **What is listed.** Each table's `.vpx`, its `.directb2s` and `.vbs` beside it, and its `.ini`. The `.ini` is
  listed but never makes a table "differ", because it is the follower's own. ROMs, colour files and playlists are
  not listed yet: they come with step 2 and 4. A follower refuses a list with a kind of file it does not know.
- **The library folder** is chosen by itself when the VPin has one table folder. With several, see "The library
  folder on a VPin with several table folders" below.
- **A list that lost much** is not published, and the **Library** page of `/pinbot setup` says why. There is no direct message and no way
  to confirm it yet: the list goes out again once the tables are back or fewer than a fifth are gone.
- **A changed curator key** is taken from the server and written to the VPin's log. Members are not told in a
  direct message yet.
- **The list number** goes up each time a listed file changes. VPX may rewrite a table's `.ini` after a play, which
  then makes a new list. See the first point under "Still to check".
- **Turning Library off** removes the list from the server and keeps who follows.

### Step 2 as built

Built as designed, except:

- **The server's folder** is a Docker volume named `library`, mounted at `/library`. Docker keeps it, so the
  server may write to it without any setup. A folder on a disk of the admin's choice is an option in DEPLOY-NAS.md.
  The limits are `PinBot__Library__MaxGb` (default 200) and `PinBot__Library__MinFreeGb` (default 10). One file may
  be 8 GB at most.
- **Uploads.** The curator's VPin first sends the signed list it wants to publish. The server checks it and
  answers with the files it lacks. Only files that list names are taken, in parts of 4 MB (the server allows 16),
  and a file counts only once its whole content matches its hash. Then the list is published; the server refuses
  it while a file is missing. A table that starts stops the upload between two parts.
- **A list that lost much.** The curator gets a direct message with **Publish the new list** and **Keep the
  library as it is**. The answer names that exact list, so a later, different list asks again. A folder that
  can't be reached is never published and has no button.
- **No room on the server** holds the list back the same way, with the reason on `/pinbot-admin library`. There
  is no direct message for it.
- **ROM and colour files.** The curator's VPin lists a table's ROM `.zip` only when PinBot is sure which ROM the
  table uses (seen running, or one ROM in the script) and sure which PinMAME folder that VPX setup uses. Colour
  files are the `.pal`, `.vni`, `.pac`, `.crz` and `.cromc` files in `altcolor\<rom>`. Alt sound is not listed.
- **On a follower** the ROM goes to the ROM folder of the VPX setup whose table folder holds the library folder.
  If that is not certain (several setups that disagree, no ROM folder), the tables are installed without ROMs.
  A table's own `pinmame\roms` folder is used when it already exists.
- **A VPin that keeps its ROMs next to its tables** gets a new table's ROM there too, and PinBot makes the folder.
  This is only for a table that has no certain place, and any doubt leaves it without its ROM: every VPX here (10.9
  or newer) must use the PinMAME plugin, with a PinMAME folder PinBot can look into or none at all; another library
  table here must have its own `pinmame\roms`, and none may show a sign of running from a shared folder; the table
  must be alone in its folder and in no competition, never seen played, and neither its ROM nor scores of it may be
  in a PinMAME folder PinBot knows. A folder whose drive is not there now counts as doubt.
- **A follower whose VPX 10.9 has no PinMAME folder at all** (`PinMAMEPath` is empty, no VPinMAME is installed and
  none of its settings are left) gets each ROM in `pinmame\roms` next to its table, with the colour files beside
  it. PinBot makes that folder. It is the only place such a VPX looks, and the table's high scores then go to
  `pinmame\nvram` next to it. Tables that were installed without their ROM before get it at the next pass; the
  tables are not fetched again. In manual mode nothing is written without the member's yes, so there the ROM
  comes with that table's next install. A follower with a PinMAME folder keeps using it, and no folder is made
  next to its tables. A relative `PinMAMEPath` stays "not certain": nothing is placed and nothing is made.
- **When such a table moves in the library**, the folder PinBot made stays where it was, with its high scores.
  The table starts fresh at its new place, as it does on the curator's VPin.
- **A ROM or colour file that is already there with other content** is left alone. The **Library** page of `/pinbot setup` says how
  many tables that is, and how many came without their ROM (added with step 4).
- **Backups** are `library-backups\<date-time>\…` in the library folder (and in the ROM folder for a replaced
  ROM). Each file gets `.pinbot-bak` added to its name, so nothing takes it for a table. A backup is deleted
  after 30 days, or earlier when the folder is over 20 GB. It is never deleted in its first 7 days, and the
  newest one never. When a table's old files would not fit, that table is not replaced or removed, and
  the **Library** page of `/pinbot setup` says why. The member can delete older backups to go on sooner.
- **The record** of placed and adopted files is `library-files.json` in PinBot's own folder. A file counts as
  unchanged by its size and time, and is read again only when the time differs.
- **A member's own table** is left alone and counted as "differs" (the offer came with step 3).
- **A changed curator key** sends each follower's member a direct message. A follower's "added 2 tables,
  updated 1" message is sent after each pass that changed something. A table whose question was answered in
  that pass has its own message, and is not counted in this one.
- **Not built:** reading the collection "at low priority". Hashing stops when a table starts; it does not lower
  its priority.

### Step 3 as built

Built as designed, except:

- **Offers have a table of their own**, `library_install`, and do not go through `setup_install`. Reason: a VPin's
  watch loop reads `setup_install` and refuses kinds it does not know, and the server recreates that table's
  list of kinds at every start, so a new kind there could reach VPins and servers from before the library. The
  library's offers are only ever seen by the library's own task.
- **One question for several tables.** When the VPin finds several tables the member changed (usual on a first
  sync), the member gets one message naming them, with one **Install** and one **Not now**. Each version of a
  table is offered once. A question nobody answers closes after 14 days.
- **Undo** is a button on the "installed" message. It puts the member's files back from `library-backups` and
  moves the curator's there. It works for the last 100 installs and as long as the backup is still kept.
- **Manual mode** asks once per list: "3 tables would be added, updated or removed. Install now?". A newer list
  replaces the question. There is no Undo for it; removed and replaced files are in the backups.
- **The ROM guard** covers more than `nvram.Owner`: a ROM `.zip` is not replaced while any competition this VPin
  knows uses that ROM (scheduled or running), or while its high-score file is still prepared or being put back.
  The watch loop tells the library's task which ROMs those are; until it has, no ROM is replaced. The held ROM
  is looked at again every 10 minutes.
- **What PinBot remembered** about a replaced, removed or moved `.vpx` is changed by the watch loop, when no
  table runs, not by the library's task. When the new table's script still names the ROM PinBot saw the old one
  use (after `VPMAlias.txt`), what was known is kept, so the table stays in its competitions. It is forgotten
  only when the script names another ROM or can't be read, or when the table was removed; then the table must be
  played once before it can be in a competition again.
- **Taking the library's version later.** After **Not now**, or a question nobody answered, the **Library** page of `/pinbot setup` says
  "**Garage** keeps your own version of 2 tables" and has a dropdown with their names. Picking
  one does what **Install** does, for that one table. The member's version goes to the backups on the VPin,
  and the "installed" message with **Undo** follows as usual. After Undo the table is offered again. So is a
  table that was installed and that the member then changed once more.
  - The server keeps the own tables each VPin named in its last report. A table is listed only while that
    report is about the current list, names the table as the member's own, and means the same version of the
    library's table as the question did. So nothing is offered for a table the member has since replaced by
    hand, that has a newer version in the library (that is a new question), or that left the list.
  - A pick is checked the same way again. A second one, one on an old answer or by someone else does
    nothing and says so.
  - The answer is private and stays private: the pick changes that same answer, to what is left.
  - At most 25 tables are listed, which is all Discord shows. With more, the answer says so.
  - The dropdown needs one report from the VPin after the server got this. The release that brought it also
    restarts PinBot on every VPin, and a VPin reports again when it starts.
  - A list's changes in manual mode are not offered this way: the next list asks again.
- **Not built:** a line on the **Library** page of `/pinbot setup` for questions that are still open.

### Step 4 as built

- **A playlist file** is any `*.multiball-playlist.json` under the curator's library folder, outside `_` and
  `nosync` folders. PinBot goes by the file name only and never reads what is in the file.
- **In the list** playlist files are a list of their own, next to the tables, with the kind `playlist`. A list
  without playlist files is the same text as before.
- **On a follower** a playlist file goes to the same path under the library folder. It is replaced when the
  curator's copy changes and moved to the backups when it leaves the list, both only while it is still the file
  the library placed. One the member has at that path with other content, or changed later, is theirs and stays.
- **No table** is touched or counted because of a playlist file. It never makes a table "the member's own", and
  it is in none of the numbers on the **Library** page of `/pinbot setup`.
- **Manual mode:** playlist files come with the member's next yes. A list in which only playlist files changed
  asks no question, so those wait for the next list that changes a table.
- **The curator's VPin** notices a changed playlist file at its next look at the folder: within the hour, or
  sooner when a table file changes too.
- **Older VPins.** Every PinBot that knows the library also knows playlist files, because all four steps are
  released together. A VPin whose PinBot is older than the library does not follow at all until it has updated
  itself. So no follower can meet a list it does not understand today.
- **A later new kind** would be refused whole by VPins that do not know it, as built in step 1: no table of that
  list is installed there. Such a VPin reports the refusal once, shows it on the **Library** page of `/pinbot setup`, sends no message,
  and does not try again by itself. It gets the list when its PinBot has updated and the server next tells it of a
  list or a change. Until then it keeps the tables it has.

### Changed after review (2026-12-21)

- **Much at once needs a yes, also in automatic mode.** When a list would replace or remove more than a fifth of
  the library's tables on a VPin, and more than 5, that VPin installs nothing by itself. It asks its member, with
  the same message as manual mode. The curator's own check does not cover this: it forgets what it published when
  its PinBot folder is lost, its key is new, or another VPin becomes the curator's.
- **A table that left the library** is decided as a whole. When its `.vpx` is the member's own by now, its
  backglass and script stay too.
- **A follower's own renames** no longer start a second pass: for 90 seconds after a pass, a changed table file
  on a follower is not taken as news.
- **The server image** runs nothing in its last build stage and holds no `/library` folder. The folder exists
  only when the compose file mounts the volume. In a container the server also checks its mount table: a library
  folder that is not a volume is refused, because files there are lost at the next update. The image sets no
  user, so the server runs as root, as it did before the library.
- **A library folder that can't be used for a moment** turns the library off, shows on `/pinbot-admin library`,
  and is looked at again every minute. The library comes back by itself.
- **The size limit** counts what is really in the folder while a new list is sent: the files of the list before
  and unfinished parts too. Parts of a list that was never published are removed when the next one starts. A disk
  that can't say how much room it has takes nothing more.
- **ROM and colour places** are checked for links out of PinMAME's folders, like table places. A folder named
  `library-backups` is no place in a list, and the curator's VPin does not list what is in one.
- **At most 100 questions** are kept for one VPin.

### Table settings (2026-12-23)

The curator sets a table up once: its view (POV), its options and its volume. Followers get each of these with the
library, and keep what they change themselves.

- **What travels:** numbers in `[TableOption]` and `[TableOverride]`, and three volume settings in `[Player]`:
  `AudioSource.PinMAME.Gain` (the ROM's sound), `SoundVolume` (playfield) and `MusicVolume` (backglass). The view of each
  view mode is one setting. They are part of the signed list, so nothing is downloaded for them.
- The cabinet view brings its eye along: `ScreenPlayerX`, `ScreenPlayerY`, `ScreenPlayerZ`, `ScreenWidth`,
  `ScreenHeight` and `ScreenInclination` in the `[Player]` section of that table's `.ini`. A view is worked out for one
  eye and one screen, so half of it gives a wrong picture. All six are sent, also those
  VPX left out of the file because they are the same in its own settings. View and eye follow together: once the member
  moves either of them, both stay theirs. In the list they are in a field of their own (`eye`), which an older
  PinBot ignores. A VPin that got a view without its eye from an older PinBot gets the eye with the next check.
- Nothing else in an `.ini` the member already has is changed. VPX's own settings, for all tables, are never touched.
- **A setting the member changed is theirs.** The VPin remembers each value it placed. A setting follows the curator only
  while it is still that value, or while the member has none. One that already is the same as the curator's counts as
  placed. A view or option set before this came is the member's own.
- **Back to the curator's:** the member takes it from the curator's post in Discord ([SHARING.md](SHARING.md)). It is then
  the same as the curator's, so it follows again.
- **When the curator takes a setting away**, it goes from the followers' tables too, under the same rule.
- **Competitions:** options can set how hard a table is, so they wait while a competition holds the table's ROM. Views and
  volume don't.
- **A table the member changed** keeps its settings like everything else about it, until they take the library's version.
  Undo brings their files back and leaves the settings. An `.ini` that is read-only is left alone.
- **Automatic mode** sets them by itself and only writes it in the VPin's log. **Manual mode** counts such a table as one
  to update, so it comes with the member's next yes.
- **An older PinBot** gets the volume levels and ignores the rest.

### A ROM's parent (2026-12-29)

PinMAME looks for a ROM's files in its own `.zip` and then in its parent's, and many `.zip` files hold only what differs
from the parent. Without the parent such a table has no sound, or does not start.

- **The curator's PinMAME says which ROM is whose parent.** PinBot asks it in a process of its own (`rom-parents`),
  without starting a game, once for each ROM while PinBot runs. It keeps the answer in `library.json`: when PinMAME can't
  answer for a while, what it said before still counts.
- **A parent's `.zip` is listed** with the table when it is in the same ROM folder as the table's own ROM. It has a field
  of its own (`parents`), which an older PinBot ignores. In the list of files it would refuse a second ROM.
- **On a follower** it goes where the table's ROM goes, also for tables that are already there. One the member has with
  other content stays, and is not counted on the **Library** page.
- **During a competition** a parent's `.zip` is held like the ROM's own. A follower's VPin also asks its own PinMAME about
  the ROMs in its competitions, because those need not be in the library. Until it has an answer, no ROM is replaced.

### The library folder on a VPin with several table folders

A folder inside another table folder never counts on its own. Among the rest, PinBot picks by itself only when
nothing speaks for another folder:

1. **Only one of them has a table in it.** An empty folder is nobody's collection. Tables in folders the library
   leaves out (`_…`, `nosync`) do not count.
2. **Exactly one of them is a table folder VPX is set to show** (`[Frontend] TableFolders` in the settings file of
   a VPX found on the VPin). That is the owner's own setting in VPX, not a guess from a folder's name.

PinBot does not go by which folder was used last, which is newer or which has more tables: a second folder is
often a new collection being built, and a wrong pick on the curator's VPin would publish the wrong tables. A pick
is written to `library.json` and never changes by itself.

When PinBot can't tell:

- The VPin installs and publishes nothing. It tells the server its folders (at most 5), and the **Library** page of `/pinbot setup`
  shows why it waits.
- The server sends the member who paired the VPin one direct message with the folders, one button each. Only that
  member can answer. The same folders are never asked about twice. A VPin paired before pairing went through
  Discord has no certain owner: nobody is asked, and the folder is chosen on the VPin.
- The VPin takes the answer only when it is one of the folders it named itself. A server can't point the library
  at any other folder.
- The answer changes the note on the VPin's waiting request, so the VPin starts within seconds, the next time Visual
  Pinball is closed.
- `pinbot scan --library "<folder>"` on the VPin still works, for any folder. A running PinBot looks at
  `library.json` every 30 seconds and acts on a new choice without a restart. Before, it only saw the choice after
  a restart: the curator's VPin slept for an hour and a follower's did not wake at all.
- Changing the folder of a curator's VPin that has already published is still held back when it would take more
  than a fifth of the tables out of the library. The curator confirms that in Discord, as before.

## Open points

- **A report holds the library's notes.** `pinbot report` adds `library.json` (without the curator key) and
  `library-cache.json`.
- **A held list says what kind of change it is.** Tables whose file name is in the new list at a new place are
  called moved ("160 of 160 tables are in a new place"), not removed. The curator is still asked: PinBot compares
  names here, not contents. Followers' VPins move such tables too and download nothing.
- **Every change in the library wakes every VPin's waiting request**, also VPins with no part in the library.
  It costs one extra request each. A wake for library VPins only would need a second signal.
- **One direct message per held list.** A curator whose folder keeps changing while a list is held gets a new
  question for each different list.

## Left out

- **Removing tables on unfollow**, a library channel, and showing VPX or VPinMAME version differences.
- **Keeping earlier lists on the server.**

**Considered instead: Syncthing** (curator send-only, followers receive-only). It already has keys kept on each
device, resuming and moves, and needs no server storage. It lacks ROM placement for different layouts, the
member's-own rule, the competition guards and Discord, and is one more program to keep running on every cabinet. It
remains the fallback if the library proves too much to maintain.

## Still to check

Looked at on 2026-12-20, from PinBot's code and from what is documented. Nothing was started or measured: no VPX,
no game, no transfer.

- **Whether VPX rewrites a `.vpx` on normal play** (it would make every played table "the member's own").
  As far as is known, no: the player does not save the table; only the editor does. What a play changes goes to
  the table's `.ini`, to `VPReg.stg` and to PinMAME's NVRAM. The library is built for this: the `.ini` is never
  compared. If a VPX version did touch the file without changing it, nothing happens either, because a changed
  time makes PinBot read the file again and compare its content. **Still unknown:** not checked on a real cabinet
  with VPX 10.9. To check: note a table's size and time, play it, exit, compare.
- **Whether Tailscale Funnel suits many gigabytes per member.** Tailscale's documentation says traffic through a
  Funnel has bandwidth limits that can't be changed, and gives no number. So a first sync of a large collection
  may take long. It can't fail half way: files come down in parts of 4 MB, a part that stopped is continued, and
  every file is checked. **Still unknown:** the real speed. If it is too slow, followers on the same tailnet or
  LAN can pair with the server's tailnet or LAN address instead; nothing in PinBot needs changing for that.