# How competitions work

For players: what PinBot posts in Discord and which games count. To connect your own VPin, see [VPIN.md](VPIN.md);
to share your tables, views and fixes, [SHARING.md](SHARING.md).

## Your initials

Put your initials in your **server nickname**, e.g. `Name | [ABC]` (more than one: `Name | [ABC,XYZ]`), and enter them
on the machine when you get a high score. Nobody registers or joins a competition; PinBot matches the initials to you.

- Initials that two members both use count for neither (PinBot can't tell who played). Both get a private message as
  soon as PinBot notices, so one of you can change.
- The competition card shows everyone who played. Scores whose initials belong to nobody, or to two members, are listed
  as "Not counted yet".
- A score entered before you added the initials to your nickname still counts once you add them, as long as the
  competition hasn't finished. PinBot reads nicknames every 10 minutes.
- Leaderboards show your name with the initials you entered, e.g. `Name (ABC)`. Your initials count for you on anyone's
  VPin.
- Several initials in one nickname, e.g. for people who share a VPin, each get their own line and place.
- Playing with a friend who isn't on Discord? `/pinbot guest initials:XYZ` makes scores entered as XYZ count for your
  guest for 24 hours (run it again to extend), including games they already played. You can host up to 5 guests.

## Challenges and the weekly competition

- **Challenges:** any member starts one with `/pinbot start`, on any game a connected VPin has, from 1 hour to 7 days
  (3 days if you don't choose). You can have 2 of your own running at a time. `/pinbot end` ends one you started; games
  already finished still count.
- **Weekly:** if a server manager turned it on, a new game starts every week at the same time, chosen from the games
  every VPin has where possible.
- One game can only have one competition at a time.

Pick the game by typing part of its name. The list shows every game a connected VPin has, and which players' VPins have
it (`all` means every VPin):

<img src="images/game-picker.png" alt="The game list of /pinbot start: AC-DC, Apollo 13, Attack from Mars and more, each with the VPins that have it" width="600">

## What PinBot posts

- **The leaderboard card**, in the challenges (or weekly) channel, pinned while the competition runs. It shows the
  standings, every participant, and which VPins are ready:
  - 🟢 **Ready on**: the competition's high-score table is in place on that VPin.
  - ⏳ **Getting ready**: for example, that table is being played right now.
  - ⚠️ **Can't run on**: that VPin can't take part in this one; its owner opens **PinBot** from the Start menu of that VPin to see why (or runs `pinbot status`).
- **📣 New challenge / New weekly competition**: when one starts. Nobody is pinged.
- **👑 … takes the lead** (a new leader), **👑 … raises the top score** (the leader beats their own best), and
  **⚡ … takes 2nd place** (any better place). Only the members just overtaken are pinged; PinBot never uses
  @everyone, @here or roles.
- **📈 … closes in on …**: a better score that keeps the same place but at least halves the gap to the player just
  ahead. Nobody is pinged. Smaller raises that change no place stay quiet; the card always shows the latest scores.
- **⏰ ends in 10 minutes**: time for one more game (not for competitions shorter than 30 minutes).
- **🏁 … has ended!**: the ten best scores, pinging the top three.

Every message about a competition has a **leaderboard** link that jumps to its card.

## Which games count

- A game counts if you **exit the table before the deadline**. Your best score counts.
- Its result must reach the PinBot server within 5 minutes of the deadline (normally it takes seconds). Then the
  standings are final: a VPin that is offline at the deadline loses its last games.
- A game started before a VPin was ready still counts if it beats that table's own high scores.
- Each ROM revision is its own game: two VPins compete together only on the same ROM. `/pinbot games` shows each.
- Scores are read from each owner's own PC, so PinBot is meant for friendly communities.

## My score didn't show up

1. Are your initials in your **server nickname** (`Name | [ABC]`), and did you enter exactly those on the machine?
2. Did you **exit the table** before the deadline? A game still running at the deadline doesn't count.
3. Is the table supported? `/pinbot games` in Discord lists the games that can be used. On the VPin, `pinbot scan` lists each table and why it can or can't be.
4. Was the VPin **online** within 5 minutes of the deadline? `/pinbot status` shows each VPin.
5. Did the machine **not ask for initials**? If Visual Pinball was already open when the competition began, the table still
   had its own high scores, and only a score that beats those is asked about. Exit the table: the next game is played on
   the competition's low scores. The card shows when a VPin is ready.
6. Still missing? Open **PinBot report** in the Start menu of the VPin and attach the zip from the desktop to a
   [bug report](https://github.com/skylerkingdev/PinBot/issues/new/choose), or give it to your server's admin.
