# PinBot

A Discord bot that runs virtual pinball high-score competitions, with scores read straight from Visual Pinball X (VPX).

Turn on your VPin and play. If a competition is running on that game, your score appears on the Discord leaderboard:
PinBot reads the high scores from the game itself and matches your initials to your server nickname.

- **Joining:** nobody signs up. Your initials in your server nickname, e.g. `Name | [ABC]`, are enough.
- **Scores:** read from the game after each play. No screenshots, no forms.
- **Setup:** paste one line on the VPin. PinBot finds Visual Pinball X and your tables by itself.
- **New tables are ready to play:** many ROMs only work after a second start. PinBot starts new ones in the background
  while Visual Pinball is closed, so your first game counts.
- **Even volume (optional):** set how loud your tables are from Discord, all at once or one by one
  ([how](docs/VPIN.md#what-it-does)).
- **Updates:** the PinBot server and every VPin install new signed releases by themselves. Nothing to maintain.
- **Share your setup:** install a table, set its view or fix its script, and PinBot offers to share it with the exact
  VPS links. Friends install a shared view or fix on their own VPin with one button, and can undo it
  ([how](docs/SHARING.md)).
- **One table collection for a group of friends (optional, off by default):** a curator's VPin sends its tables to
  your own PinBot server, and the VPins of members who follow get the same tables and keep them up to date
  ([how](docs/LIBRARY.md)).

Your own high scores are backed up before a competition and put back exactly as they were after it
([how](docs/NVRAM-SAFETY.md)). PinBot uses about 20 MB of memory and sleeps while a table runs.

<img src="docs/images/leaderboard.png" alt="A finished challenge's leaderboard card in Discord: Batman Dark Knight, with Alex first, Sam second and Jo third" width="600">

<img src="docs/images/takes-the-lead.png" alt="PinBot's posts as the lead changes hands: Sam takes the lead, then Alex takes it back, pinging Sam" width="800">

## On your cabinet's wheel

[Multiball Launcher](https://github.com/skylerkingdev/multiball-launcher), a virtual pinball frontend, shows PinBot's
competitions when both are on the same PC:

![Multiball Launcher's wheel, three times: a weekly competition's standings over the table's picture, starting a challenge from a table's options, and the final standings after a challenge has ended](docs/images/on-the-wheel.jpg)

- Tables with a competition get PinBot's face and a playlist of their own. The picture shows the best scores, your
  place and the time left, and your new place after each game.
- Hold Start on a table to start a challenge, without opening Discord.
- The final standings stay on the table for a day.

It is a separate project, and neither one needs the other. PinBot works with any frontend, or none; another one can show
the same things ([how](docs/VPIN.md#for-a-frontend)).

## Join a competition (VPin owners)

1. In your Discord server, run `/pinbot pair`. Only you see the reply: a link to download `pinbot.exe` and a one-time
   pairing line.
2. Run `pinbot.exe` on your VPin. If Windows warns about it (*unknown publisher* or *Windows protected your PC*), choose
   **More info → Run anyway**.
3. Paste the line and press Enter. PinBot installs itself and starts with Windows.
4. Put your initials in your server nickname, e.g. `Name | [ABC]`, and enter them on the machine when you get a high
   score.

More: [On your VPin](docs/VPIN.md) (troubleshooting, uninstalling), [How competitions work](docs/PLAYING.md) and
[Sharing your setup](docs/SHARING.md).

## Set up PinBot for your Discord server (admins)

About 45 minutes, once:

1. [Run the PinBot server](docs/DEPLOY-NAS.md) on a Synology NAS or any always-on Docker host.
2. [Connect it to Discord](docs/DISCORD-SETUP.md): create the Discord app and choose PinBot's channels.
3. Invite your members to run `/pinbot pair`.

## Requirements and limits

- **VPin:** Windows 10 or 11 with Visual Pinball X 10.9 or newer. Only ROM-based (PinMAME) tables whose ROM has a memory map; original
  and EM tables can't be used. A game counts once you exit the table.
- **Server:** an always-on Docker host (a Synology NAS guide is included) and a free Tailscale account, which gives it a
  public HTTPS address without opening router ports.
- **Discord:** *Manage Server* rights on your Discord server, for the setup.
- **Trust:** scores are read on each owner's own PC, so PinBot is for friendly communities, not prize tournaments.

## Commands

| Command | What it does |
|---|---|
| `/pinbot start` | Start a challenge on a game, from 1 hour to 7 days |
| `/pinbot status` | What's running, who leads, and each VPin |
| `/pinbot games` | Every game you can start a challenge on |
| `/pinbot end` | End a challenge you started |
| `/pinbot guest` | Let a friend without Discord score with their own initials for 24 hours |
| `/pinbot pair` | Connect your VPin |
| `/pinbot utils updates` | Whether PinBot shares the tables, views (POVs), settings and script fixes you change |
| `/pinbot utils library` | Follow your community's table library, if it has one, and see whether your VPin is up to date |
| `/pinbot utils volume` | Set how loud your tables are, all at once or one by one |
| `/pinbot utils frame` | Put a frame around the score display of your dot matrix games, or take it away |
| `/pinbot utils vpx` | Update Visual Pinball on your VPin to the version the library's curator runs, with Undo |
| `/pinbot help` | How PinBot works |
| `/pinbot-admin weekly` | Server managers: the automatic weekly competition |
| `/pinbot-admin channels` | Server managers: where PinBot posts |
| `/pinbot-admin library` | Server managers: turn the table library on (pick the curator's VPin) or off |

## Documentation

- **Players:** [On your VPin](docs/VPIN.md), [How competitions work](docs/PLAYING.md),
  [Sharing your setup](docs/SHARING.md), [How your high scores are kept safe](docs/NVRAM-SAFETY.md)
- **Admins:** [Run the PinBot server](docs/DEPLOY-NAS.md), [Connect it to Discord](docs/DISCORD-SETUP.md),
  [Security](SECURITY.md)
- **Developers:** [Development](docs/DEVELOPMENT.md), [Server reference](docs/SERVER.md),
  [How releases are signed](docs/CODE-SIGNING.md), [Table updates design](docs/TABLE-UPDATES.md),
  [Library design](docs/LIBRARY.md)

## Release signing

Every release is built here by GitHub Actions and signed with the project's release key; servers and VPins install an
update only when its signature matches. `pinbot.exe` is not signed with a Windows code-signing certificate, which is why
Windows warns the first time you run it. It sends data only to the PinBot server it was paired with. Details:
[CODE-SIGNING.md](docs/CODE-SIGNING.md).

## Development

Requires Windows and the .NET 10 SDK; the server tests also need PostgreSQL. See [DEVELOPMENT.md](docs/DEVELOPMENT.md).
Issues and pull requests are welcome.

## License

MIT. Game memory maps from [Pinball Memory Maps](https://github.com/tomlogic/pinball-memory-maps) (ODbL);
see [NOTICE.md](NOTICE.md).
