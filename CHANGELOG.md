# Changelog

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
