# NVRAM safety

Your own high scores are backed up and verified before a competition and put back byte-for-byte after it; this page
explains exactly how, for anyone who wants to check. PinBot replaces a player's own NVRAM only for a competition, with
this procedure, and to set its volume when the player asks for that. It also makes a file that is missing or that its game never set up
(rule 7 has both). Code:
`src/PinBot.Agent/Nvram/NvramCoordinator.cs` (lifecycle) and `src/PinBot.Agent/Scoring/CompetitionImage.cs`
(competition file).

## Lifecycle

```text
Preparing --> BackedUp --> Ready --> PendingRestore --> Restoring --> Restored
    |             |                                         |
    +-> Abandoned (live file untouched; retried)            +-> NeedsRecovery (both copies kept)
Refused: this ROM cannot get a verified competition file (nothing touched)
```

Each competition gets its own journal folder in `%LOCALAPPDATA%\PinBot\nvram\<time>-<competition>-<rom>-<id>\`. It holds:
- `entry.json`: state, hashes and history
- `original.nv`: the read-only backup
- `competition-final.nv`: the competition's last state, kept for reference

## Rules

1. **Journal before change.** Every step is recorded (temp file, flushed to disk, then renamed) before the live file changes.
2. **Verified backup first.** The player's `.nv` is copied, re-read, compared by SHA-256, and marked read-only. A backup is never overwritten or deleted by PinBot.
3. **Whole-file swaps only.** A new live file is written to `<rom>.nv.pinbot-tmp` in the same folder, flushed, verified, then renamed over `<rom>.nv`. At every instant the live file is one complete file: the original or the competition file.
4. **Never a file in use.** A score file is only swapped right after its own save or while no VPX runs; never otherwise. This one rule holds for putting a competition file in place and for putting the player's own file back.
   - *While no VPX runs:* no VPX process is open, and none closed in the last 3 s.
   - *Right after its own save:* PinMAME saves a table's score file once, when the table stops, and reads it only when a table starts. So for a moment after the save no game can be using that file. PinBot swaps it then only if it is certain who saved: exactly one VPX is open, it was open before the save, no VPX closed within 2 s before the save or since, and the save is at most 1.5 s old. This is what lets a VPX that stays open on its own wheel take part. Measured on a cabinet with VPX 10.9's own wheel: the wheel is back about 1.6 s after the save, and the same table cannot have its ROM running again before about 3 s. A swap that would come later than 1.5 s waits until no VPX is open.
   - A save is always read before its file is swapped. Windows is asked afresh immediately before each rename, and once more right after it. If a VPX is open then, the file's next save is checked against what PinBot put there. A game that had loaded the old file and saved it over the new one is found this way: a competition file is prepared again from the file as that game left it, and a player's own file is put back again. Nothing is lost in either case, and that game does not count.
   - PinBot never blocks or ends a game. It opens score files so that PinMAME can always write them.
5. **Restore byte-for-byte.** At the end, the backup is re-verified against its journaled hash, written back the same way, and the live file's hash is checked against it. A backup that doesn't verify stops everything (NeedsRecovery) and nothing is overwritten.
6. **One owner per file.** A second competition on the same `.nv` waits until the first is restored, so its backup is the player's own file, never another competition's.
7. **A missing file is made, one with a score in it never replaced.** A competition file is only ever made from a score file that is there. When a table has none, its ROM is installed and its file has one certain place, PinBot has the ROM make it (`src/PinBot.Agent/Nvram/RomPreparer.cs`): VPX's own PinMAME runs the ROM two to four times for 20 s of the ROM's own time, in a process and a folder of its own, at the lowest priority, while no VPX is open. A file whose factory high scores are not there yet, or that no competition file could be made from, is not used: the ROM is started again, four times at most. The result is written beside its place and renamed into it only if no file is there at that moment, under rule 4. It is not read as a game, and from then on it is the player's own file like any other. Nothing is put where an unfinished competition still has scores to give back. A ROM that crashes or hangs ends only its own process. A score file that its game never set up counts as missing too: a Gottlieb System 3 game in PinMAME can start with every setting at 0, and then takes coins but never starts a game. PinBot replaces such a file only if no copy of its high-score table holds an initial or a score, copies it to `nvram-kept` first, and prepares a competition that had refused it again. A ROM that leaves no usable file is tried again when its files change or PinBot is updated, and until then its table waits for one start by hand.
   The other change PinBot makes to a player's own file is its volume, and only when the player asks with `/pinbot setup`. It copies the file to `nvram-kept` first and changes the volume and its check value where the memory map says they are, only if they are valid there. The copy and the new file are read again and compared by SHA-256 before the rename, and the live file must still be the one that was copied. It follows rules 3 and 4, and waits while a competition holds or may still hold that file. If nothing was changed, no copy is kept. A read-only file is left alone.
8. **Single process.** `watch` and `uninstall` take a per-journal lock. A busy lock skips the pass, and the next tick retries.
9. **A competition file is never a player's own.** Before any file is backed up as a player's own, PinBot reads the file itself, whatever its journal says. A competition file starts with a fixed ladder of scores. If two places next to each other still hold two neighbouring ladder scores, the file is not backed up, and that table is not prepared until its owner acts. One score that happens to equal a ladder value is not enough to refuse a file.

## The competition file

It is the player's own `.nv` with only the main high-score values replaced by a nonzero descending ladder, e.g. 50,000 / 40,000 / … / 10,000:
- Checksums the map defines over changed bytes are recomputed.
- The result is decoded and must show the ladder, the same initials, and unchanged Buy-In and mode-champion entries.
- Only score and checksum bytes may differ from the original.

Settings, audits and everything else stay as they were. The file is kept for the whole competition, with no reset between games.

A ladder rather than zeros: on a real VPin, an all-zero Baywatch table asked for initials 6 times in one game; the ladder asked once. Coverage: a verified image builds for all 316 reference ROMs that store initials. ROMs without initials are refused.

## Recovery after a crash or power loss

On startup and every tick, unfinished journal entries are reconciled from the live file's content.

| Interrupted in | Live file is | Result |
|---|---|---|
| Preparing | untouched | Abandoned; prepared again |
| BackedUp | the original (possibly played since) | swap retried; a changed file restarts preparation from it |
| BackedUp | the competition file (possibly played since) | Ready: the swap had completed |
| BackedUp | neither, by hash and content | **NeedsRecovery** |
| Restoring | the original | Restored |
| Restoring | the very file PinBot put back, with games played on it since | Restored; those games stay |
| Restoring | anything else, with the backup verified | restore retried |
| any | backup missing or changed | **NeedsRecovery**; nothing overwritten |
| — | `entry.json` unreadable | **NeedsRecovery**; that folder is left alone |

"By content" means: a competition file's main table holds ladder values, while the player's file holds their own (initials, score) pairs.

Every row is covered by tests, including a simulated crash at each of 8 steps and a tampered backup (`tests/PinBot.Agent.Tests/CoordinatorTests.cs`).

## Manual recovery

`pinbot status` shows any `NEEDS RECOVERY` entry with its folder. `original.nv` in that folder is the verified original; `entry.json` records its SHA-256 as `OriginalSha256`. With Visual Pinball closed, copy it over the live `.nv` to restore the player's file by hand.

## A table that moves or goes away

- PinBot knows its competition file as a file, not by what is in it. Windows gives every file on an NTFS drive a
  number. The number stays the same when the file is renamed or moved on that drive, and when PinMAME saves into it.
  A copy has another number, and so has the file after a move to another drive. PinBot writes the number down when
  it puts the competition file in place.
- A table that is moved or renamed on its drive while its competition file is in place is followed: the player's own
  scores go back where the table now is. PinBot looks again at every start, after every game and when a folder changes.
- Where the number does not follow (the table or its score file went to another drive, the file was copied and the
  old one deleted, the drive is not NTFS, or it is a network share), PinBot is not certain which file it is. Then it
  writes nothing. The entry is closed when the competition ends, and the player's own scores are kept as below.
- A table that is gone from the PC when its competition ends closes its entry. The player's own scores are copied to
  `%LOCALAPPDATA%\PinBot\nvram-kept\<rom> - your scores before competition <n>.nv`, and `pinbot status` says so. Nothing
  waits on that entry any more. PinBot puts the scores back by itself only if that same file comes back (the table
  is moved back on its drive), or if the table's folder comes back without a score file.
- To have kept scores back yourself: rename the table's `.nv` (so it is not lost), then copy the kept file to its
  name. Nothing is overwritten that way.
- A closed entry ends for good when a new competition is prepared at its place. It never puts its old scores over a
  later competition's file. Its kept file stays.
- A copy of a table made during its competition (or a second name for its score file) is caught by rule 9. If it is
  still exactly the unplayed competition file, it gets the player's own scores when that competition is over. If
  someone played on it, PinBot does not change it and says what to do.
- If a table comes back with a file PinBot can't tell from a lost competition file, that one table is not prepared, and
  the log says why and what to do.
## Known limits

- With VPX left open on its own wheel, a table nobody plays stays as it is until VPX is closed or the table is played (rule 4). So:
  - A game played on a table after its competition ended runs on the competition file. It does not count. Its entry is replaced when the player's own file is put back right after that game. The player's own file comes back intact.
  - A competition that starts while VPX is open is prepared on that VPin when VPX is closed, or right after the table's next game. That game ran on the player's own scores. It counts only if it is certain that it began after the competition did; when VPX was already open before the start and no other game ended in between, that is not certain, and it does not count. The game after it counts.
- With a frontend that starts VPX once per table, a competition that starts while a table is played is prepared when that table is closed, not during the game.
- A VPX that closes without saving (a crash, or closed from Windows) leaves no game: PinMAME saved nothing, so there is nothing to read.
- Detection relies on the process name `VPinball*`. Another emulator writing the same `.nv` would not be seen.
- Changes to settings or audits made during a competition are not merged back. The original is restored as it was.
- VPin Studio competitions must be switched off on the same VPin; its resets would fight PinBot's.
- A competition file played until none of PinBot's starting scores are left cannot be told from a player's own file by any means. If such a table is copied to a second place, also while its competition still runs, the copy's scores (which the player did earn) are taken as that copy's own; the true original is still put back at the first place, or kept.

## Platform rules

Some ROMs check their high-score table and reset it to factory values when it looks wrong. Each rule below was found
on a real VPin, and the competition file follows it:

- **Stern SAM:** every high-score entry carries a checksum16 over its bytes from the initials to the next entry, less
  2 bytes, stored in the last two (0xFFFF minus the byte sum, little-endian). It holds on all 21 SAM maps across 120
  real NVRAM files (545 entries). PinBot derives it for the maps that list none (AC/DC, Avengers, Batman Dark Knight,
  Metallica 1.80h, Spider-Man, Transformers, TRON, Walking Dead).
- **Capcom:** the 77-byte high-score block (initials and scores) is kept twice more at ROM-specific places. PinBot finds
  both copies in the player's file and writes the same bytes into them.
- **Gottlieb System 3 / Premier** (Street Fighter II, Super Mario Bros, Class of 1812, Rescue 911, Wipe Out): the
  table is kept three times, 128 or 256 bytes apart, and all three are written. The settings are kept the same way, and
  the ROM loads its factory settings only when the copies disagree. Blank ones agree, so for a first score file PinBot
  makes them differ between two starts, and blanks what the ROM did not use (`src/PinBot.Agent/Scoring/FirstStart.cs`).
- **Gottlieb System 80B:** each score has a 4-bit checksum (the low-nibble sum of its initials and score cells, mod
  16), and the top entry is copied into the data at offsets 0, 59 and 118. PinBot writes both. Only the "8-digit A"
  and "8-digit B" layouts (Genesis, Hollywood Heat, Monte Carlo, …) are offered; other 80B layouts are not.
- **Williams System 11** (Dr. Dude, Whirlwind): the ROM raises a laddered Champion, so the Champion stays the
  player's own and the ladder fills the places below it.
- **Data East:** Hook and Star Wars put back their factory table when the top score is below a floor of their own (Hook:
  its factory top score, one point less was enough), so the top score stays the player's own and the ladder fills the
  places below it (self-test 2026-11-03; Lethal Weapon 3 kept either table).
- **Sega Whitestar:** long names (South Park, 10 characters) end at a `[` marker after a repeat of the last letter
  (`ABCC[[[[[[` is ABC).

Backup copies are looked for on every platform. A file whose copies cannot be found, or whose checksums do not follow
the rule, gets no competition file.

## A ROM that rejects its competition file

A game that was saved over a competition file with every previous high score gone means the ROM rejected that
file. The VPin then:

- keeps the evidence in `%LOCALAPPDATA%\PinBot\diagnostics\<rom>-<time>\`: `competition-file.nv` (what the ROM
  loaded), `after-game.nv` (what it left) and `original.nv` (the player's own file);
- records the ROM as rejected in `state.json` and drops its competitions, so the player's own file is restored under
  rule 4 (even with the server unreachable);
- re-sends its inventory at once with that table not eligible ("this ROM reset its high scores on a competition file").
  The server stops sending that game's competitions there, the pick list no longer counts the VPin for it, and running
  and future cards for the game show **⚠️ Can't run on <VPin>** with that reason.

`pinbot status` lists rejected ROMs with their evidence folders. A rejection is lifted only by a newer release that
lists the ROM in `RejectedRom.FixedInThisRelease` (`src/PinBot.Agent/LocalState.cs`) alongside its fix; should the fix
not hold, the ROM is rejected again after one game. The game that showed the reset never counts (a reset never
qualifies), and other VPins are unaffected.

## Emulator self-test

`tools/PinBot.SelfTest` (`pinbot-selftest.exe`, run on a VPin with VPX closed) boots every competition-eligible ROM
in PinMAME (libpinmame, no VPX) three times on scratch copies: the player's own file (control), a naive ladder with no
checksum or copy fixes, and PinBot's competition file. Each run powers on, waits, inserts coins, presses Start and waits
again. PASS = the ROM reset the naive file (so it checks its scores) and kept PinBot's; OK = it kept both (play proves
it); FAIL = it reset PinBot's file (the files are kept). The VPin's real NVRAM, ROMs and settings are only read.

On 100 ROMs the first run gave 51 PASS, 40 OK and 9 FAIL; the platform rules above cover all nine.
