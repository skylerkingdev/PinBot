# PinBot plugin for Visual Pinball X 10.9

PinBot installs this folder into `<VPX 10.9 folder>\plugins\pinbot` of each VPX 10.9 setup it finds. It keeps the folder up to date after each PinBot update. VPX runs a plugin it doesn't ship with only once its settings file says `[Plugin.PinBot] Enable = 1`. PinBot adds that line while VPX is closed, unless the entry already has a value. `pinbot uninstall` removes the folder and that section.

VPX 10.9's frontend (the wheel) plays many tables in one VPX process. From outside, PinBot can't tell when a game starts or ends, or which table is being played. This plugin writes one small file per VPX process to `%LOCALAPPDATA%\PinBot\bridge\vpx-<pid>.json` (or `PINBOT_HOME` if it is set). The file is replaced on each change and says one of three things:

- `table`: a table started (with its path)
- `wheel`: the wheel is back, so the previous game has closed and PinMAME has saved its NVRAM
- `ending`: the game is shutting down

The plugin reads and writes nothing else. It writes nothing if PinBot isn't installed. Without the plugin (VPX 10.8, or VPX launched per table by Popper and other frontends), PinBot watches each VPX process as one game, as before.

## Licence

This plugin is licensed under GPLv3 or later (see `LICENSE`), because it includes VPX's plugin API headers (`vpx/plugins/*.h`, unchanged from vpinball commit 3c345b007db38932b95e2bc36f8ebb2f8da57f56). The rest of PinBot is MIT licensed.

The source is in the `plugin/` folder of https://github.com/skylerkingdev/PinBot.

## Building

Visual Studio 2022 with the C++ tools and CMake:

    cmake -S plugin -B plugin/build -A x64
    cmake --build plugin/build --config Release

The output is `plugin/build/pinbot/plugin.cfg` and `plugin-pinbot64.dll`. `publish.ps1` runs these steps and builds the result into `pinbot.exe`.
