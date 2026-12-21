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

## Done on 2026-12-22 (after the first hand-over)

- Never-played wording: the card names the VPins where the table has no score file ("New on ..."), the PinBot window
  says it on that VPin, docs say "the first time the table is open". No direct message.
- Plurals through `PinBot.Contracts.Plural`. Not changed: server log lines, and `LibraryWorker.LostMuch` ("1 of 1
  tables"), which only shows for a library of fewer than five tables.
- The VPinMAME line is printed only when a table has no place for its scores because of it.
- The setup window prints only the VPX and table folders found, the table count, and that PinBot runs
  (`Discover(brief: true)`); the details are printed when PinBot starts watching.

## Next, in this order

### A. The two cabinet checks for D

The coordinator runs them (`cabinet-checks.md`). Adjust `AfterSave` if a table can load in under 3 s.
### B. The rest of the queue

`queue.md` here: item 2 (small follow-up, own PR off `master`), then item 3 once D is merged. Its line about
`SessionWatcher.cs:1269` no longer applies: that code is gone in D.
