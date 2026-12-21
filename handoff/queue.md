# PinBot work queue (kept by the PinBot session, 2026-12-21)

Data for whoever picks this up; the coordinator's messages are the authority.

## State
- PR 16 merged as master 984c179.
- PR 17 (`upkeep`, draft, base master) at fa595b3, CI green. Waiting for the coordinator to merge. Not to be merged by the PinBot session.

## 1. Option D (after PR 17 is merged; new branch off master, own draft PR)
Decided by the user: no VPX plugin; a game ends when PinMAME saves the ROM's score file.
- Read after the save has settled and parses; always full sharing; check every watched folder when a VPX exits.
- One rule for prepare and restore: right after a ROM's own save only when exactly one VPX process runs and none exited within about 2 s of the save; otherwise only while no VPX runs.
- "No VPX runs" path: check, write, check again; if a VPX appeared, log it and check that file at its next save (if the swap was overwritten, reopen the entry and swap again under the same rule).
- Keep only -PrefPath / -Ini reading from a running VPX (to find PinMAME folders).
- Delete: plugin/, CMake step, GPL headers and mentions, VpxPlugin.cs, bridge and tests, [Plugin.PinBot] edit, process-as-session, table from command line, LastTable, handoff/overlap rules, per-ROM locking by process.
- Leftovers are part of done: plugins\pinbot folder (only if its plugin.cfg is ours), whole [Plugin.PinBot] section whatever Enable says, %LOCALAPPDATA%\PinBot\bridge, state fields that only served plugin/bridge. Once, while no VPX runs, one log line per item. Find setups by: old remembered launches (last read), discovery, shortcuts, default settings file, VPX log's settings file and application path. `pinbot uninstall` cleans the same. Mark the one-time cleanup with the release it can go in; dated line in DEVELOPMENT.md. Proposal: once every known cabinet reports a D version, and no sooner than two releases later.
- Also in D: remove sessions.jsonl (and from `pinbot report`); remove --tables / --vpx remembered overrides (say what replaces them); the ROM's own save must fill table-to-ROM knowledge (LocalState.Observed / Inventory.Follow / WithRemembered) so tables whose script names several ROMs keep eligibility.
- Untouched: journal, restore, content gate, Library. "Playing" becomes "a VPX is open".
- Docs: NVRAM-SAFETY.md rule 4 and the accepted wheel cost; README, VPIN.md, SERVER.md, DEVELOPMENT.md, NOTICE.md. Server/Discord texts that name the plugin or wheel reporting.
- PR lists every remaining hit for plugin, bridge, Plugin.PinBot, vpx-, BRIDGE, PluginDir with why it stays. Report net lines removed.
- Tests: one VPX per table; wheel (several saves in one process); save with no new high score; crash (no save); two VPX processes; competition ending mid-game; update mid-competition; the two race checks.
- Needs one real wheel session on a cabinet: confirm the save on return to the wheel, time the 2 s margin and the reload.

## 2. Small follow-up after PR 17 merges (not in D)
- Inventory.cs ~156: ROM counted as installed from the family zip (t2.zip for t2_l8) in a split set.
- Stale ServerOffsetSeconds applied to offline games after the clock is corrected.
- Doc comments LocalState.cs:37 and AgentSync.cs:155.
- SessionWatcher.cs:1269 uses the uncorrected StartedUtc in the first-game message.
- Server, own commit: Discord channel env vars (DiscordApi.cs 33-34, deploy/docker-compose.yml 56-57) duplicate /pinbot-admin channels. First say what a server whose .env still sets them would do (the NAS may). Fold the library_follow ALTERs (Schema.sql 373-376, 399-400) into CREATE TABLE only if no released server ever ran them (check release tags).

## 3. After D is merged: table updates and sharing streamlined with the Library (own branch and PR)
Verify each finding on the code before acting.
1. A shared fix on a library follower is an unlisted .vbs, so LibraryInstaller (~249-255) treats the table as the member's own. Recognise a .vbs PinBot installed (fixes.json); pick the plain, safe answer for the next library version.
2. One install-with-Undo for setup_install and library_install if clearly simpler; older VPins refuse unknown kinds (LIBRARY.md 247-250). If not simpler, say so and don't.
3. "You already have this" instead of Install when the VPin has exactly that content; no share DM for a change that leaves the file as it was.
4. One DM helper (MemberSync 69-80, SetupInstalls 232-243, TableUpdatePublisher 155-170; LibraryService 735-752 reusable), one allowed_mentions builder, duplicated Trim / mode-name / Code helpers, pairwise pov/fix branches in Interactions 135-142.
5. TABLE-UPDATES.md as plain user docs; LIBRARY.md "not released" and "To check before step 2".
6. Question for the report: can the 8 MB VPS catalog fetch happen only when a table needs matching?

7. User-approved: a follower of the sharer's library who presses "Use this fix" on a share from that curator gets no Install. The private answer says, per VPin, that it comes with the curator's library and arrives by itself (or "already there" when the files match). Non-followers keep Install as now. The clash fix (1) stays as the safety net. Optional: one line on the public post when the sharer is a curator.
   - A POV is different: the library never updates an .ini after first placing it, so a follower should still get Install for a POV. Say what was chosen and why.
   - In the report: how long it takes today from a curator changing a table to followers receiving it (detect, publish, fetch).

## Found on the way, not assigned
- The Library worker keeps the Installations it got at start; a VPX or table folder found later reaches it only after a restart.


## Status 2026-12-21

- Item 1 (option D): built on branch `no-plugin`, draft PR https://github.com/skylerkingdev/PinBot/pull/18. Not merged. Waits for the two cabinet checks in `pinbot-d-cabinet-checks.md` (same folder).
- Order after that: item 2 (small follow-up, own PR), then item 3 once D is merged.

## 4. Library pass progress (user-approved 2026-12-22; after D, with item 2's follow-up or its own small PR)
From the laptop follower test: a 38 GB first sync printed nothing for hours. Between the folder pick and the end-of-pass totals (LibraryWorker.cs, the lines that log "added N tables" and "N tables to get") the agent logs nothing.
- One line per table as it is placed, in the window and the log, e.g. "[library] 12 of 154: Attack from Mars (Bally 1995), 214 MB". The same for moved and removed tables.
- `/pinbot library` shows "getting 12 of 154" during a pass. Report progress at most once a minute, not per file. Reuse the existing report; no new message to anyone.
- Amendment (user's idea): the download figures go in the same per-table line, nothing separate. E.g. "[library] 12 of 154: Attack from Mars (Bally 1995), 214 MB · 3.1 of 38 GB · 4.2 MB/s · about 2 h left".
  - Speed is averaged over the pass so far, not per file, so it does not jump. Bytes adopted without a download don't count towards speed.
  - Time left only once a few minutes of data exist.
  - The same three figures in `/pinbot library`'s "getting 12 of 154" during a pass.
  - At the end of the pass, the total downloaded and the average speed are added to the existing totals line.
  - No stored history, no charts.
- Keep it to that.

## Status 2026-12-22
- Item 1 (option D) is ready for review on `no-plugin` (PR 18), CI green, with the wording fixes. Waits for the two cabinet checks and the user's test competition.