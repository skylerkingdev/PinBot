# Option D: the two cabinet checks (for the coordinator to run)

PR: https://github.com/skylerkingdev/PinBot/pull/18 (draft, branch `no-plugin`). Written 2026-12-21 by the PinBot session.

Neither check needs a new PinBot build. Check 1 only watches VPX and PinMAME. Check 2 is done after the release is on the cabinet.

## Check 1: the wheel session (before merging)

What it must show:

- A. PinMAME saves `<rom>.nv` when a table stops back to VPX's own wheel, while the VPX process stays open. (The one link the source reading could not prove.)
- B. How long after that save the same table can be loaded again at the earliest. The code allows a swap up to 3 s after the save (`SessionWatcher.AfterSave`).
- C. How a save looks to Windows: how many notifications, over how many milliseconds. The code waits 250 ms without change before reading.
- D. When VPX is quit from a table: how long the save comes before the process is gone. The code treats a VPX that closed less than 2 s before a save as a possible saver (`SessionWatcher.ExitMargin`).

Run (read-only; it starts nothing and changes nothing; Ctrl+C stops it; the record lands on the desktop):

```powershell
powershell -ExecutionPolicy Bypass -File "C:\Users\Admin\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc\side-session-notes\local_7cc578cd-c8a6-4fbf-b6f4-a73a3ffc220d\Watch-Saves.ps1" -NvramDir "<the PinMAME nvram folder VPX 10.9 uses>"
```

Give every score folder in use, comma separated (`pinbot scan` lists them as "nvram:"). A table with its own `pinmame\nvram` folder needs that folder named too.

Then, with VPX 10.9 on its own wheel:

1. Start a ROM table from the wheel. Play one ball, or just start a game and drain. Leave the table back to the wheel. Wait 10 s.
2. Start the same table again as fast as you can after leaving it. Leave it again.
3. Start another ROM table, leave it to the wheel.
4. Start a table and quit VPX from inside the table (not via the wheel).
5. Stop the script.

Read from the record:

- A: after each "leave to the wheel" there is an `NV` line for that ROM and no `VPX CLOSED` line before it. If there is no `NV` line until VPX closes, option D does not work on the wheel as built: tell me, do not merge.
- B: in step 2, the time from the `NV` line (leaving) to the first `LOG` line of the next load of that table. If VPX's log shows nothing usable, the time from the `NV` line to when the table's playfield appears, by eye, is enough. Wanted: clearly more than 3 s. If it can be under 3 s, I lower `AfterSave` (the check after the write still catches the case; this only makes it rarer).
- C: the number of `NV` lines per save and the time from the first to the last. Wanted: well under 250 ms.
- D: in step 4, the time from the `NV` line to `VPX CLOSED`. Any value is fine for safety (a VPX that closes after the save always blocks the swap); I only want to know it.

Send me the record file, or these four findings.

## Check 2: the cleanup (after the release is installed on the cabinet)

Before the new release arrives, with VPX closed, note:

```powershell
Get-ChildItem "<VPX 10.9 folder>\plugins\pinbot"
Select-String -Path "$env:APPDATA\VPinballX\10.9\VPinballX.ini" -Pattern "Plugin.PinBot" -Context 0,3
Copy-Item "$env:APPDATA\VPinballX\10.9\VPinballX.ini" "$env:TEMP\VPinballX-before.ini"
Get-ChildItem "$env:LOCALAPPDATA\PinBot\bridge", "$env:LOCALAPPDATA\PinBot\sessions.jsonl"
```

(Use the settings file that VPX really runs with if it is not the default one: `pinbot scan` names it.)

After PinBot has updated itself and VPX has been closed for about 10 s, check:

1. The newest file in `%LOCALAPPDATA%\PinBot\logs` has one `[cleanup]` line per item: the plugin folder, `[Plugin.PinBot]` per settings file, `sessions.jsonl`, `bridge`. No `[cleanup] ... could not be removed` line.
2. `<VPX 10.9 folder>\plugins\pinbot` is gone. The other folders in `plugins` are untouched.
3. `fc "%TEMP%\VPinballX-before.ini" "%APPDATA%\VPinballX\10.9\VPinballX.ini"` shows only the `[Plugin.PinBot]` section missing (its header and its lines), nothing else.
4. `%LOCALAPPDATA%\PinBot\bridge` and `sessions.jsonl` are gone.
5. Start VPX: it starts as before and its log shows no error about a PinBot plugin.
6. Play one game from the wheel and leave the table: PinBot's log shows `=== Game g-........  <rom>` within about a second, while VPX is still open.
7. Restart PinBot (or wait for the next start): no second `[cleanup]` run.

A VPin where the cleanup could not finish (a file in use) tries again every 10 minutes while VPX is closed, and says why in the log.
