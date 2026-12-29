# On your VPin

For VPin owners: installing PinBot, what it does on your PC, its commands, and removing it. How competitions work in
Discord: [PLAYING.md](PLAYING.md). Sharing tables, views and fixes: [SHARING.md](SHARING.md).

## Install

PinBot needs Visual Pinball X 10.9 or newer. With an older VPX it reads no scores, and it tells you so.

In your Discord server, run `/pinbot setup` and press **Pair your VPin**. Only you see the reply: a download link for `pinbot.exe` and a one-time
line like `https://pinbot.example.ts.net/pair/ABCDE-FGHJK` (it expires after 15 minutes). Run `pinbot.exe` on the VPin.
If Windows warns about it (*unknown publisher* or *Windows protected your PC*), choose **More info → Run anyway**. Then
paste the line and press Enter, and give the VPin the name others will see (or press Enter to keep the PC's name).

PinBot installs itself in `%LOCALAPPDATA%\PinBot`, starts minimized, and starts whenever you log in to Windows. Open
**PinBot** from the Start menu to see its status.

## What it does

- After each game it reads the ROM's high scores and sends new ones to your community's PinBot server. A game is over
  when the table stops and saves its scores. It does not matter what started VPX: a frontend, a double-click, or VPX's
  own wheel.
- When a competition starts, it prepares that game's high-score table the next time Visual Pinball is closed: your own
  table is backed up and verified, and the competition starts from a low score ladder. At the end your own table is put
  back exactly as it was. Details: [NVRAM-SAFETY.md](NVRAM-SAFETY.md).
- It tells the server which tables you have: each table's name, version, ROM, backglass, the hash of its script, and
  the view settings of the mode you play in, its table options and volume levels. When a table's script changes and its version doesn't, it also sends the
  changed lines (never the whole script). This is how PinBot offers to share your setup ([SHARING.md](SHARING.md));
  only what you choose to share is posted.
- When you press **Install** on a friend's shared POV, settings or script fix, it installs it while Visual Pinball is closed,
  after checking it again itself (see [Files it writes](#files-it-writes-for-a-shared-pov-settings-or-fix)).
- When you press **Update** in Discord (`/pinbot setup`, **Visual Pinball**), it updates Visual Pinball itself (see [Updating VPX](#updating-vpx)).
- It updates itself from the PinBot server: signed releases only, and only while Visual Pinball is closed.
- If it crashes it restarts itself. After 3 crashes within 10 minutes it stops trying until you next log in to Windows,
  and **PinBot report** in the Start menu collects what happened.

### VPX 10.9

PinBot works with several VPX installs side by side. For each VPX it reads the settings file that VPX runs with to find where its PinMAME keeps NVRAM. A table in a folder of its own with its own `pinmame` folder (the layout VPX 10.9 recommends) needs nothing else: no shared PinMAME folder, no setting, and no installed VPinMAME.

PinBot does not depend on one layout. For each table it lists every folder its high scores could be in: the table's own `pinmame` folder, the folder in VPX's settings, and the folder of an installed VPinMAME. Whatever is not there is simply left out. When several are left, the first game you play shows which one it is, and PinBot remembers that. A competition only ever touches a file PinBot is sure about. If it is not sure about one table, only that table waits, never the others.

A new table is ready for your first game. PinMAME gives a table its score file only once its ROM has run, and many ROMs need two starts before they work. PinBot does that for you: while Visual Pinball is closed, it starts the ROM twice in the background, without a window or sound, and puts the finished score file in place. It takes under a minute for a table, and longer when many are new. It stops the moment you open Visual Pinball and carries on later. A score file that is already there is never replaced. If that does not work, `pinbot scan` says so. The ROM's zip may be incomplete, and a few ROMs, such as Gottlieb System 3, only work with their table. Start that table once yourself, or put the ROM right and PinBot tries again within the hour.

Tables come with very different volumes. In Discord, `/pinbot setup` has **Volume**. **All tables** sets every table on your VPin to the level you type (0 is silent, 100 is the loudest), and new tables too, when PinBot prepares their score file. **One table** sets just one; part of its name is enough. **Leave new tables alone** lets new tables keep their own volume again. It changes nothing back, and tables still waiting for a volume stay as they are. PinBot does this while Visual Pinball is closed. A table in a competition gets it when that is over and your own high scores are back. Only the volume in the score file changes, and the file as it was is kept in `%LOCALAPPDATA%\PinBot\nvram-kept`. PinBot knows where most Williams and Bally tables from the 1990s and most Stern tables from 2006 to 2014 keep their volume, and leaves the others alone, and also a score file that is read-only. If your VPin follows the table library by itself and you never chose a volume, new tables get the curator's.

Older tables and tables without a ROM have no such volume. If the curator turned one down in Visual Pinball, a VPin that follows the library gets that level too, also for tables it already has. If PinBot asks before it installs, the level comes with your next **Install**. A level you set yourself stays yours.

A VPin that follows the library gets the curator's view (POV) and table options the same way, one by one. What you change yourself stays yours, and PinBot never replaces it. A cabinet view brings the player position and screen size it was made for, for that table only. Your VPX settings for all tables and your graphics settings are never touched. Table options wait while a competition runs on that table, because some set how hard it is. To take the curator's setting after all, press the button under their post in Discord.

When you move or rename your table folder, or give each table a folder of its own, PinBot keeps what it learned. It finds each table again by its file name and its ROM. A table on a drive that is unplugged is left alone. If you move a table to another drive while it is in a competition, PinBot cannot be certain the score file there is the one it prepared. It then changes nothing, keeps your own scores in `%LOCALAPPDATA%\PinBot\nvram-kept`, and leaves that one table out. `pinbot status` says so. To put it right, rename the table's `.nv` (so it is not lost) and copy the kept file to its name. The same goes for a copy of a table made during its competition and played on. Moving or renaming on the same drive is followed by itself. PinBot looks in the table folders VPX names and in a `Tables` folder next to VPX, up to three folders deep. A table anywhere else is known after its first game.

PinBot puts nothing into VPX and changes none of its settings, unless you ask for the [frame](#a-frame-around-the-score-display) or a [VPX update](#updating-vpx), or [set up your controls](#setting-up-your-controls). It only watches the folders where PinMAME saves score files. When a table stops, PinMAME saves that table's score file, and PinBot reads it. So every game is read on its own, also when you play one table after another from VPX's own wheel without closing VPX.

If you leave VPX open on its own wheel, three things wait until you close it. Closing it once, or restarting the PC, lets them through.

- A new competition's table is prepared, and a finished one is put back, when VPX is closed. A table you play in the meantime is handled right after that game. [NVRAM-SAFETY.md](NVRAM-SAFETY.md) says what that means for a game played in between.
- PinBot updates itself.
- Shared POVs, settings, fixes and your community's library are installed.

Earlier releases added a small plugin to VPX 10.9 (`<VPX 10.9 folder>\plugins\pinbot`, and a `[Plugin.PinBot]` section in VPX's settings file). It is no longer used. PinBot removes both by itself the first time Visual Pinball is closed, and `pinbot uninstall` removes them too. A settings file PinBot can't change (a read-only one) is left as it is; the section does nothing without the plugin.

It stays out of the way: below-normal priority in Windows' efficiency mode, about 15–20 MB of memory, asleep while
VPX is open. When idle it checks for VPX every 5 seconds and keeps one quiet connection to the server. New or changed
tables and saved score files are noticed through Windows file notifications, not by scanning.

### Setting up your controls

Open **Set up my controls** in the Start menu to tell VPX 10.9 about your buttons, your plunger and your nudge. It never
opens by itself, and PinBot works the same if you never use it.

- Close Visual Pinball first. The window then asks for one thing at a time: press this button, pull the plunger, push the cabinet.
- You can skip anything. What you skip stays as it is.
- A button you set replaces the old button. The keyboard key for the same job keeps working too.
- If a button you press already has another job, it asks before you save whether the button should do both.
- If nothing feels your push, you can use nudge buttons instead. If you choose **I press buttons** and set one, a nudge sensor left in the settings is turned off.
- If Windows has an old calibration that makes your plunger rest in the wrong place, it offers to clear it. That counts for every
  game on the PC. A copy is kept next to VPX's settings; double-click it to put the calibration back.
- Nothing changes until you click **Save** at the end. **Undo** brings your old controls back, also when you open it again later.
- If you have several copies of VPX 10.9, it sets up the one whose settings were saved last. The top of the window says which.

### A frame around the score display

**Frame** on `/pinbot setup` in Discord puts a plain dark frame around the score display of games with a dot matrix, or takes it
away. It is off until you turn it on. PinBot does it while no table is running, and tells you when it is done.

- Other games, such as those with number displays, look as before.
- PinBot makes a folder of its own, `%LOCALAPPDATA%\PinBot\frame`, and names it in one line of VPX's settings
  (`LayoutFolder` under `[Plugin.Nixie]`). VPX's own files are not changed. **Off** takes both away again, and so does
  removing PinBot.
- If your VPX already has a frame or a layout folder of its own, PinBot asks first: **Use PinBot's frame** or **Keep
  mine**. Your files are never changed, and **Off** brings your own frame back.
- On a score screen that is very wide and low, a frame would only make the scores small, so PinBot leaves it out.
- A table from the library that brings its own score display layout (Ghostbusters does) gets the frame there too, when
  its display is a single dot matrix. **Off** puts the curator's layout back. A layout you put beside a table yourself stays as it is.

### Updating VPX

**Visual Pinball** on `/pinbot setup` in Discord shows which VPX your VPin has, and which one the VPin of your library's curator has. If the
curator's is newer, there is an **Update** button. PinBot never updates VPX without it.

- PinBot downloads that exact version from VPX's own GitHub page and compares it with the checksum GitHub gives for it.
  If anything doesn't match, nothing is changed.
- The change itself waits until no table is running, and takes a few seconds. PinBot sends you a direct message when it
  is done, or why it could not be done.
- Only VPX's own program files are replaced. Your settings, tables, ROMs and high scores stay as they are, and so do
  plugins and other files you added. If you edited one of VPX's own scripts, your edited copy is replaced too and kept in
  the backup.
- The replaced files are kept in the folder `pinbot-vpx-backup` inside your VPX folder. **Undo** in the direct message, or
  on the **Visual Pinball** page of `/pinbot setup`, puts them back. Only the last update can be undone.
  If you edited a replaced file since, your copy stays next to the old one, with `.pinbot-old` at the end of its name.
- If the PC is switched off in the middle, PinBot puts the old version back the next time it runs.

PinBot updates only the standard 64-bit version of VPX 10.9 or newer. If you have another build, or more than one VPX
10.9, it says so and leaves VPX alone.

## Commands

Run these in a Command Prompt with the installed copy, e.g. `"%LOCALAPPDATA%\PinBot\pinbot.exe" status`.

| Command | What it does |
|---|---|
| `pinbot status` | Pairing, whether PinBot runs and starts with Windows, its release, competitions |
| `pinbot scan` | Show the VPX installs and tables PinBot found, and which tables can be in competitions |
| `pinbot scan --library DIR` | Choose the table folder your community's library uses. Only needed when you have several table folders and did not answer PinBot's question in Discord |
| `pinbot report` | Logs and state in one zip on the desktop, to attach to a bug report. Also in the Start menu as **PinBot report**. It never holds your server credential, the name of your Windows user folder or your PC's name |
| `pinbot pair LINE` | Pair again with the line from `/pinbot setup` (or `pinbot pair URL CODE [--name NAME]`) |
| `pinbot watch` | Show each game's high scores in this window as they happen. Close the minimized PinBot window first: only one runs at a time |
| `pinbot read FILE.nv` | Decode a ROM's high scores |
| `pinbot diff BEFORE.nv AFTER.nv` | Compare two NVRAM files |
| `pinbot challenge start TABLE.vpx HOURS` | Start a challenge on a table, as this VPin's owner. `pinbot challenge end ID` ends one they started. Made for other programs: see [For a frontend](#for-a-frontend) |
| `pinbot controls` | [Set up your buttons, plunger and nudge](#setting-up-your-controls) in VPX 10.9. Also in the Start menu as **Set up my controls** |
| `pinbot uninstall` | Put back your own high scores, unpair, and stop starting with Windows (also **Remove PinBot** in the Start menu) |
| `pinbot help` | All commands |

Running a different `pinbot.exe` by double-clicking it replaces the installed copy.

`watch` marks each new entry `QUALIFIED` or `NOT QUALIFIED` with the reason, and during a competition
`competition <id>: COUNTS` or why it doesn't.

## Troubleshooting

- **My score didn't show up:** see [PLAYING.md](PLAYING.md#my-score-didnt-show-up).
- **PinBot says it needs VPX 10.9 or newer:** it found only an older VPX. Install VPX 10.9 and start a table with it
  once. PinBot finds it by itself. Your own high scores are untouched, and `pinbot uninstall` still works.
- **PinBot found no tables:** start a table in VPX 10.9 once. PinBot then finds VPX and your tables by itself. It looks in the table folders named in VPX's own settings, so a folder you add there is found too.
- **PinBot says the server no longer knows this VPin:** it was removed on the server, or the server was set up again. Run `/pinbot setup` in Discord, press **Pair your VPin**, open **PinBot** from the Start menu and paste the line. Your own high scores are not touched.
- **A table is listed as unsupported:** its exact ROM revision has no memory map yet (see below).
- **Anything else:** open **PinBot report** in the Start menu and attach the zip from your desktop to a
  [bug report](https://github.com/skylerkingdev/PinBot/issues/new/choose).

## Uninstall

Close Visual Pinball, then open **Remove PinBot** in the Start menu. It asks once, and its window stays open so you
can read what happened. It puts back your own high scores, unpairs, removes PinBot from Windows startup and the Start
menu, and removes what an earlier release put into VPX. The kept copy of an older VPX (after an update you asked PinBot for) goes too; the
VPX you use stays as it is. It refuses if Visual Pinball is open, a high-score table could not be put back, or an
update of VPX was cut off and could not be put back; the window says why.

The command `"%LOCALAPPDATA%\PinBot\pinbot.exe" uninstall` does the same without asking.

To remove everything, delete the folder `%LOCALAPPDATA%\PinBot` afterwards. PinBot tells its server when it is removed,
and your VPin is then no longer listed there. If the server could not be reached, it leaves the VPin out by itself
after 30 days without contact.

## Tables

`pinbot scan` lists how each table's ROM was found:

| Source | Meaning |
|---|---|
| `Observed` | A real game wrote this ROM's `.nv` file: verified |
| `Script` | One `cGameName` in the table script: verified once played |
| `Ambiguous` | The script names several ROMs, or the same `.nv` exists in several folders |
| `Unknown` | No ROM in the script (original table, or the ROM is chosen at run time) |

A ROM is **unsupported** when no memory map exists for that exact revision. It is listed, never guessed.

### Hardware families proven in real competitions

Each family below has run a full competition on a real VPin: the competition table was prepared, the game's scores
counted, and the player's own high scores were put back afterwards.

| Hardware family | Proven with |
|---|---|
| Williams WPC | Attack from Mars, Twilight Zone, Cirqus Voltaire |
| Williams System 11 | Jokerz!, High Speed |
| Data East | Time Machine, Lethal Weapon 3, Baywatch |
| Stern SAM | AC/DC, Transformers, Star Trek |
| Stern and Sega Whitestar | Lord of the Rings, Starship Troopers |
| Gottlieb System 3 | Street Fighter II |
| Gottlieb System 80B | Genesis |
| Capcom | Big Bang Bar |

Other ROMs with a memory map also work. If a ROM ever wipes its high-score table during a competition, PinBot stops
offering that ROM on that VPin, puts the player's own scores back, and keeps the files needed to fix it (see
`pinbot status`).

Cirqus Voltaire only asks for initials once a score beats its 5th place, which on the factory table is 30,000,000. A
competition starts from a low ladder, so it asks like any other table.

## Files

Everything lives in `%LOCALAPPDATA%\PinBot` (set `PINBOT_HOME` to use another folder):

- `pinbot.exe`: the installed copy
- `nvram\`: one folder per competition with the verified backup of your own high scores
- `outbox\`: scores waiting to reach the server
- `logs\`: the newest 14 days, at most 5 MB a day
- `competitions.json`: what runs on your tables and how it stands, for a frontend to show
- `state.json`: pairing, the VPX installs seen running, and which ROM and NVRAM file each table uses
- `diagnostics\`: files kept when a ROM rejected a competition table
- `scripts\`: a compressed copy of each table's script, to work out the changed lines of a fix (unused ones are
  dropped after 30 days)
- `setup-backups\`: the `.ini` or `.vbs` each install replaced, so Undo can put it back
- `vpx-updates\`: what the last update of VPX changed, so Undo can put it back
- `fixes.json`: the script fixes installed on this VPin
- `rom-start\`: there only while PinBot prepares new tables
- `update\`, `crashes.txt`, `tables-cache.json`: PinBot's own bookkeeping

### For a frontend

PinBot works without any frontend, and it does not know which one you use. A frontend can show your competitions:

- It reads `%LOCALAPPDATA%\PinBot\competitions.json`. The file names the running competitions, their tables on this
  VPin, when they end and everyone's best score, yours marked `mine`. It also lists the tables a challenge can be started on.
  A competition that has ended stays in the file for a day with its final standings: `endsUtc` is in the past then.
  Its times fit this PC's clock, also when that clock is wrong: the time left is `endsUtc` minus the PC's time.
  PinBot replaces the file when something changes. It holds names as Discord shows them, and no Discord ids.
- To start or end a challenge it runs `pinbot challenge` and reads the one line of JSON it prints: `ok`, `message`, and
  `ask` when the message is a question. Yes is the same command with `--anyway`.

### Files it writes for a shared POV, settings or fix

Only after you press **Install**, and only next to that one table:

- **POV:** the table's `.ini` (VPX's table settings). Only the `View…` lines of your view mode under
  `[TableOverride]` are replaced; every other line stays. Every line installed must be a view setting with a number,
  or nothing is written.
- **Settings:** the same `.ini`. Only the table options and volume levels in the post are changed, each a number.
  Table options are not installed during a competition on that game.
- **Script fix:** a `.vbs` with the table's name, which VPX runs instead of the script inside the `.vpx`. The `.vpx`
  is never changed. It is written only if your script is exactly the one the fix was made from and the result is
  exactly the shared script. A fix whose new lines start programs, open files, reach the network or change the
  registry is refused, and none is installed during a competition on that game. An existing `.vbs` is copied to
  `setup-backups\` first. When you install a new version of the table, PinBot renames its fix to `.vbs.pinbot-old` so
  it doesn't override the new script.

**Undo** in the direct message puts back exactly what was there before.
