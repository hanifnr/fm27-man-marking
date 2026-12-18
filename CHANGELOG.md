# Changelog

## 1.1.1 — 2026-12-18

- Fix: with FM in another language (e.g. Portuguese), opponents were drawn on top of each other in
  the middle of the pitch. The mod now reads FM's own position names (it briefly sets one unmarked
  player to Mark Specific Position, like it already does for the opponent list) and places opponents
  correctly in any language.

## 1.1.0 — 2026-12-18

- **Windows works.** The 1.0.0 startup crash is fixed: on Windows the mod now hooks FM only when
  you first open the window (`[Debug] SetDataHook = onF7`). The first time in a session, switch to
  another screen and back to Tactics once.
- The window now opens with **Ctrl+M** instead of F7 (F7 clashed with other FM mods). The key is
  configurable: `[General] Hotkey` in `BepInEx/config/fm27.manmarking.cfg`.
- Reset all asks for a second click; a drag is cancelled when FM loses focus; dropping between
  opponents shows a hint instead of doing nothing; short Mark Position arrows stay dashed.
- Opponent names no longer overlap ours; window title and hotkey hint in the header; the window
  fits narrow screens.

## 1.0.0 — 2026-12-16

First public release.

- In-game Man Marking window (F7): drag to mark a position, Shift + drag to mark a player, drag to
  empty space to unmark, double-click for Mark Tighter, double-click an opponent to switch Position /
  Player, Reset all.
- Works before and during a match (during a match, open the match's Tactics screen, then F7).
- Substitutes are shown in place of the player they replaced, with the instructions FM gave them.
- Only your own team's tactic is ever changed: during a match FM also sends the opponent's tactic,
  which the mod now recognises and ignores.
- The opponent list is read even when nobody is set to Mark Specific Player yet, and refreshed when
  you move on to another match.
- Fix: reading the squad no longer leaves bindings behind in FM (empty bench places never answer).
