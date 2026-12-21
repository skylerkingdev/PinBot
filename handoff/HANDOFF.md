# Hand-over (delete this folder before PR 18 is merged)

Written 2026-12-21 by the PinBot session, because the machine it ran on was shut down. A new session can go on from
this branch alone. The coordinator session's messages are the authority; this is only a record.

## Where things stand

- Branch `no-plugin`, draft PR https://github.com/skylerkingdev/PinBot/pull/18, base `master` (3523898).
- Option D is built and CI was green on `a25754e`. The PR text says what was done, what was kept on purpose, and lists
  every remaining mention of the plugin.
- Not merged. It merges after the user's test competition, and only by the user or the coordinator. Never by a
  PinBot session.
- Not verified on a real VPin: that PinMAME saves when a table stops back to VPX's own wheel, the 3 s and 2 s
  margins (`SessionWatcher.AfterSave`, `ExitMargin`), and the plugin cleanup. The steps are in `cabinet-checks.md`
  here, with the read-only recorder `Watch-Saves.ps1`.
- Server tests need PostgreSQL and run only in CI. Locally, `RestartTests.A_restarted_watcher_takes_over_from_one_that_died`
  fails on a PC where PinBot is installed; it passes in CI.

## Rules that still hold

- Never push or commit to `master`, never merge, never mark ready, never enable auto-merge.
- On a live cabinet: never run a built agent against the real server, never touch `%LOCALAPPDATA%\PinBot` or VPX's
  settings, never stop the running `pinbot.exe`, no game launches. Tests use `PINBOT_HOME` and temp folders.
- `Players:` lines go in the report, not in commits (the coordinator squashes).
- PinBot sends a direct message only about something the member started. Never unprompted.

## Next, in this order

### A. Never-played wording (user-approved, not started; wording only, no new feature)

Facts: PinMAME saves the score file when the table is closed, not when a ball game ends. So on a never-played table,
everything played the first time it is open is uncounted, not just one game. Quitting before the ROM has started can
leave a file PinBot won't trust.

- **Card (server):** no line when every joined VPin has the table's score file. Otherwise one line naming the VPins
  that have none: "New on Sam's VPin: start the table once, wait for its attract mode, then quit. Every game after that
  counts." A name is dropped once that VPin has the file. Reuse the readiness update the card already has: no new loop,
  one edit per change. No direct message for this (the user decided against it).
- **PinBot window and status (agent):** only on a VPin where that competition's table has no file. After the first
  time the table was open: "<Table> was new on this VPin, so these games did not count. It is ready now: your next
  games count."
- **Docs:** where they say "first game", say the first time the table is opened, in the same plain words. Check
  against the `Players:` line released in 3523898.
- **To confirm from the code and say in the report:** that "no file at its one certain place" is what the agent
  reports today, that the server has it per VPin, and what is shown when a VPin has several places and none holds a
  file.
- **To list in the report, without changing them:** any existing direct message that the member did not start.

Where the words are today:

- `src/PinBot.Agent/Sessions/SessionWatcher.cs` about line 412: readiness detail "never played there: the first game
  creates the score file and does not count" (this is what reaches the server per VPin and competition).
- `src/PinBot.Agent/Sessions/SessionWatcher.Games.cs` about lines 371-375: the window line after the first save.
- `src/PinBot.Agent/Discovery/Inventory.cs` lines 42-56: `FirstGameNote` and the "play once to enable" problem text.
- `docs/NVRAM-SAFETY.md` rule 7, `docs/VPIN.md` lines 40-42. Look in `docs/PLAYING.md` and the server's card code
  (`src/PinBot.Server/Discord`) too: they were not searched yet.
- Tests that assert on the words: `tests/PinBot.Agent.Tests/DiscoveryTests.cs` ("play once").

It can go into PR 18 or into the small follow-up PR. It touches the server's card, so it needs CI for its tests.

### B. The rest of the queue

`queue.md` here: item 2 (small follow-up, own PR off `master`), then item 3 once D is merged. Its line about
`SessionWatcher.cs:1269` no longer applies: that code is gone in D.
