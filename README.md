# FM27 Man Marking

A one-screen man-marking editor for Football Manager 27, as a BepInEx 6 (IL2CPP) plugin.

Out of the box FM has your players defend their zones. Proper man-marking means opening each
player's instructions one by one. This mod puts it all on one screen: press **Ctrl+M** and drag.

It only sets FM's own built-in instructions (Mark Tighter, Mark Specific Player, Mark Specific
Position), the same ones you can set by hand. It does not touch the match engine, and whatever you
set shows up in FM's normal tactic screens.

![Demo: drag, Shift + drag, double-click, Reset all](docs/media/demo.gif)

![The Man Marking window (Ctrl+M) over FM's tactics screen](docs/media/window-1.png)

What the mod set, in FM's own instruction screen (Mark Tighter + Mark Position):

![FM's player instructions showing Mark Tighter and Mark Position](docs/media/window-2.png)

## Controls

| Action | Result |
|---|---|
| Drag your player onto an opponent | Mark Specific Position (that opponent's position) |
| Shift + drag onto an opponent | Mark Specific Player |
| Drag away from everyone | Unmark |
| Double-click your player | Mark Tighter on / off |
| Double-click an opponent | Switch his markers between Position and Player |
| Reset all (click twice) | Clear every marking instruction |
| Ctrl+M, X or click outside | Close |

Open FM's **Tactics** screen once per session first; the window tells you if you haven't.
During a match, open the match's **Tactics** screen, then press Ctrl+M: changes made there apply to
the match.

**Changing the key.** Ctrl+M is the Control key on Mac too. If it clashes with another mod, set
`Hotkey` in `BepInEx/config/fm27.manmarking.cfg` (e.g. `F7`, `Ctrl+K`, `Ctrl+Shift+M`) and restart FM.

Instructions belong to the tactic slot (like all FM player instructions), not to the person:
whoever plays that slot gets them, and a substitute takes over the instructions of the player
they replace. Save your game to keep the changes.

If nobody in your team is set to Mark Specific Player yet, the mod briefly sets one unmarked
player to it to read the opponent list from FM, then sets them back.

## Compatibility

| | |
|---|---|
| FM version | tested on 27.2.x (Steam). Other versions show a warning in the window. |
| macOS | Apple Silicon, with the FM27 BepInEx package below. Tested. |
| Windows | x64, BepInEx 6 IL2CPP bleeding edge (be.788 or newer). Confirmed working by a Windows tester; reports welcome. |
| Online / network games | not tested; don't use it there |

## Install

### macOS (Apple Silicon, Steam)

1. Install the community package
   [FM27 BepInEx 6 IL2CPP for macOS](https://sortitoutsi.net/content/78080/fm27-bepinex-6-il2cpp-for-macos-apple-silicon-latest-macos-no-game-files-modified)
   and follow its steps (Terminal lines + Steam launch option). Launch FM27 once.
2. Unzip this mod's release zip into the `FM27-BepInEx` folder (next to `fm.app`), so you get
   `FM27-BepInEx/BepInEx/plugins/ManMarking/ManMarking.dll`.
3. Launch FM27, open Tactics, press Ctrl+M.

### Windows

1. Download BepInEx 6 IL2CPP for Windows x64, build be.788 (the build the mod is compiled against):
   [BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.788+5b766a3.zip](https://builds.bepinex.dev/projects/bepinex_be/788/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.788%2B5b766a3.zip)
   from the [BepInEx bleeding-edge builds](https://builds.bepinex.dev/projects/bepinex_be) page.
   Extract it into the FM27 game folder (the one with `fm.exe`), then launch FM27 once and wait
   for the main menu; the first launch takes longer while BepInEx generates its files.
2. Unzip this mod's release zip into the same game folder, so you get
   `BepInEx/plugins/ManMarking/ManMarking.dll`.
3. Launch FM27, open Tactics, press Ctrl+M. The first time in a session, switch to another screen
   and back to Tactics once so the mod can read your tactic. If it doesn't load, please open an
   issue with `BepInEx/LogOutput.log` attached.

### Updating

Delete the old `BepInEx/plugins/ManMarking` folder first, then unzip the new release. Make sure
there is only one `ManMarking.dll` anywhere under `BepInEx/plugins`: with two, BepInEx silently
loads one of them, which may be the old one.

## Uninstall

Delete the `BepInEx/plugins/ManMarking` folder. Instructions you set stay in your tactic as normal
FM instructions; clear them first with Reset all if you want them gone.

## Privacy

No network access, no telemetry. The mod writes a log and a settings file
(`ManMarking.json`) in its own plugin folder.

## Disclaimer

Unofficial fan mod, not affiliated with or endorsed by Sports Interactive or SEGA. Use at your own
risk and back up your saves. FM updates can break it until the mod is updated.

## Feedback

Bugs and ideas: open an issue. Please include your FM version, OS, and the logs:

| OS | BepInEx log | Mod log |
|---|---|---|
| macOS | `…/Football Manager 27/FM27-BepInEx/BepInEx/LogOutput.log` | `…/FM27-BepInEx/BepInEx/plugins/ManMarking/ManMarking-events.log` |
| Windows | `<FM27 game folder>\BepInEx\LogOutput.log` | `<FM27 game folder>\BepInEx\plugins\ManMarking\ManMarking-events.log` |


## Building from source

Needs FM27 with BepInEx installed (the build compiles against FM27's generated interop assemblies,
which are never copied into the output) and the .NET SDK. `make install` builds and copies the
plugin into the macOS FM27 BepInEx folder; `make help` lists the other targets.

## Support

The mod is free and stays free. If it saved you time, you can support its development at
[ko-fi.com/hanifnr](https://ko-fi.com/hanifnr).
