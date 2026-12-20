# Library: design

Status (2026-12-20): design only, nothing built. Comes after the Multiball Launcher refinements in that repository's
`docs/TABLES-AND-PLAYLISTS.md`, which it relies on (scan when the wheel comes back, follow moved tables, playlist
files in the tables folder).

A community's curator keeps their VPin's table collection, and the VPins of members who follow it get the same
tables, with the same backglasses, ROMs, script fixes, views and playlists, and keep them up to date by themselves.
Made for a small group of friends who play one curated collection.

## Rules

- **Off unless an admin turns it on.** Until an admin picks the curator's VPin, nothing of it runs: no background
  work on the server, no library addresses, no scanning or downloading on any VPin. A community that never turns it
  on never notices it.
- **Walled off from competitions.** Its own background loop, its own tables, its own endpoints; every pass in its
  own `try/catch`, like the VPS catalog (`Vps/VpsCatalog.cs`). Nothing it does, or fails to do, can stop or change
  competitions, results or leaderboards.
- **Separate from sharing.** It has its own commands and never posts in the updates or setups channels.
  The one link: what the library installs is never taken for a member's own change (see
  [PinBot's own change detection](#pinbots-own-change-detection)).
- **The community hosts its own files.** The table files are kept by the community's own server, on its own storage,
  and served only to its own paired VPins that follow the library. This replaces PinBot's "nothing is hosted" rule
  for communities that turn Library on: the admin who turns it on is responsible for what their server keeps and
  sends. README, SECURITY.md and TABLE-UPDATES.md say so.
- **A compromised server still cannot push code.** A `.vpx` and a `.vbs` are programs. The curator's VPin signs the
  library and every follower checks that signature, so a compromised server or network can withhold updates but
  cannot slip in a file.
- **No assumed layout.** The library is the curator's folder tree, whatever its shape, placed under each follower's
  own tables folder; PinMAME's files go wherever that follower's PinMAME looks for them. VPX 10.8, 10.9 and custom
  layouts all work.
- **Hobby software:** every piece reuses what PinBot already has where it can, and adds no failure point that isn't
  needed.

## Roles and commands

| Who | Command | What it does |
|---|---|---|
| Admin | `/pinbot-admin library curator:<VPin>` | Turns Library on with that VPin as the curator's |
| Admin | `/pinbot-admin library off` | Turns it off everywhere; tables already copied stay where they are |
| Member | `/pinbot library follow mode:<auto\|manual>` | That member's VPin follows the library (one VPin each, chosen like `/pinbot pair` does) |
| Member | `/pinbot library unfollow` | Stops following; asks once: **Keep the tables** (default) or **Remove them** (backed up first) |
| Member | `/pinbot library` | Mode, whether the VPin is up to date, and what is waiting |

- **Automatic** (the default): changes install by themselves when no table is running, followed by an optional short
  DM ("Added 2 tables, updated 1").
- **Manual:** a DM for each batch of changes, with **Install** and **Not now**.
- `/pinbot status` gains a line per following VPin: up to date, N changes waiting, not enough disk space, or an older
  VPX or VPinMAME than the curator's (shown, never enforced).
- No channel of its own: the DMs and `/pinbot library` are enough, and a channel is one more setting to keep.

## What is in the library

The curator's VPin already lists its tables (`Discovery/Inventory.cs`). Every table in its tables folders is in the
library, except one in a folder whose name starts with `_`, or a folder that holds a file named `nosync`; that folder
and everything under it stay out. Renaming a folder to or from `_` takes a table out of, or back into, the library.

For each table:

| Role | Files | Placed on a follower's VPin |
|---|---|---|
| table | the `.vpx` | at the same path under the follower's tables folder |
| sidecars | files next to it with the same base name: `.directb2s`, `.vbs`, `.ini` | next to the table |
| ROM | the table's ROM `.zip` | where the follower's PinMAME looks for ROMs for that table |
| colour and sound | altcolor, altsound and serum files for that ROM | where the follower's PinMAME looks for them |

Also in the library: playlist files (`*.multiball-playlist.json`) in the tables folders, which Multiball shows as
playlists.

Never in it: NVRAM and anything else PinMAME writes, `VPinballX.ini`, Multiball's pictures and data (they live in
Multiball's own folder), and every file not listed above.

**Where PinMAME looks.** The agent already works out each VPX setup's NVRAM folder, and that a table-local
`pinmame\roms` folder wins over the global ROM folder (`Discovery/VpxSetups.cs`). It gains the same for ROM, altcolor,
altsound and serum folders: the table's own `pinmame` folder if there is one, else the folders PinMAME is set to use.

## The list and its signature

The curator's VPin turns its tables into a **library list**: for every file, its path relative to the tables folder
(or its role, for PinMAME's files), its size and its SHA-256, grouped by table. A table's files always change
together.

- It is signed with a **curator key**: an ECDSA P-256 key the curator's VPin creates by itself the first time it
  is picked, with the code that already signs releases (`UpdateSigning.NewKey`, a new payload with its own
  `pinbot-library|` prefix). The private key never leaves that VPin and is stored with Windows DPAPI, like the
  VPin's credential.
- A follower's VPin keeps the curator's public key from when it started following, and installs only files listed
  in a list that key signed, with matching size and hash.
- **If the curator's key changes** (the VPin was reinstalled, or the admin picked another one), followers stop
  installing and their members get a DM: "The library's curator VPin changed: keep following?" One click accepts
  the new key.
- Paths are checked on the follower: relative, inside the tables folder or a PinMAME folder, with an allowed
  extension for their role. Anything else refuses the whole list.

## How files travel

- **Curator to server.** When the curator's tables change (the agent's existing file watchers, then the same
  45-second wait as table updates), its VPin builds a new list, uploads every file whose hash the server doesn't
  have, then publishes the signed list. Hashes are cached by size and modification time, like the script cache
  (`TableScriptCache.cs`), so only changed files are read again; the first time, the whole collection is read once,
  at low priority. Uploads go in parts (requests are capped near 30 MB) and continue where they stopped.
- **Server storage.** Files are kept by hash in a new `library` volume on the server's host (`./data/library` in
  `deploy/docker-compose.yml`). A renamed table or a file shared by two tables is kept once. The server keeps the
  files of the current list and the previous one, so the last change can be undone, and deletes the rest.
- **Server to followers.** The long-poll answer (`AgentCompetitionsResponse`) gains the library list's number, as
  `Setups` was added: 0 means Library is off or the VPin doesn't follow, and the agent does nothing. When it changes,
  the VPin fetches the list and downloads what it is missing, with range requests so a dropped 500 MB download
  continues where it stopped. All library addresses sit under `/api/v1/agent/`, which Tailscale already forwards, and
  require the VPin's credential.

## Installing on a follower's VPin

- Downloads go to a staging folder in PinBot's own folder and are checked (size, hash, signature) before anything is
  touched. Disk space is checked first; too little is reported, not filled up.
- A table's changes are installed together, when no table is running (`SessionWatcher.NoTableRunning` and the quiet
  period, as for POV installs). Competitions don't hold them: a fix found during a competition reaches everyone at
  once. (PinBot treats each ROM revision as its own game, so a table update that changes the ROM revision moves that
  VPin to the new game.)
- Every file replaced or removed is copied to `library-backups` first.
- **A table that moved** (same hashes, new path) is moved on the follower's VPin, never downloaded again. Multiball
  follows the move and keeps its plays and playlists.
- **A table taken out of the library** is removed from followers' VPins (backed up).
- The VPin keeps a record of every file the library placed and its hash. **It only ever changes or removes files it
  placed**; a member's own tables and files are never touched.

### Files a member changed

A file follows the curator until the member changes it. Then it is theirs:

- The VPin notices that a placed file's hash differs from what it placed (a POV set in VPX, a script edited) and
  marks it as the member's own.
- A later change to that file in the library is never installed by itself, in either mode: the member gets a DM
  offering it, with **Install** and **Not now**, and Undo after installing, the way POVs and script fixes are offered
  today.
- Everything else of that table keeps following the curator.

## PinBot's own change detection

Files the library installs must not look like a member's own table update, POV or script fix, or members would be
asked to share what they just received. As for setup installs today (`TableUpdates.RecordAsync` drops changes that
match a recent install), the server records what the library installed on each VPin and the agent reports it, so
those changes start no question and no post.

## Server pieces

- `LibraryService`, its own `BackgroundService`, started only while a curator is set (a row in the `setting` table).
  It removes old files and expires waiting offers. Every pass is caught and retried with back-off.
- Tables: `library_list` (published lists), `library_follow` (VPin, mode, accepted curator key), `library_placed`
  (what each VPin reports it placed and owns), `library_offer` (offers for members' own files).
- Endpoints under `/api/v1/agent/library/...` (list, file upload in parts, file download with ranges, report). They
  answer 404 while Library is off.
- Commands in `Discord/Interactions.cs`; DMs and buttons with their own `lib:` custom-id prefix.

## Build order

1. Server: the curator setting, the volume, lists and file storage; the curator's VPin builds, signs and uploads its
   list.
2. Followers in automatic mode: download, check, install whole tables, backups, moves and removals.
3. Members' own files and their offers; manual mode.
4. Unfollow, `/pinbot library`, status lines, the curator key change.

Each step is tested with fakes for the server and the files, then between two real VPins.

## Open questions

- **Bandwidth.** Followers download from the server's host, over its home upload and Tailscale Funnel. Check whether
  Funnel suits many gigabytes per member; if not, followers can use the server's tailnet address instead.
- How many earlier lists should the server keep files for: one, or a few?
- Whether to let an admin pick more than one curator later (one library each). Not planned.
