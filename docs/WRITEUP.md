# Pillars of Eternity II: Deadfire (2018)

Write-up in the game template of the
[Co-op Anything](https://github.com/cranebeaker/coop-anything) playbook
([templates/game.md](https://github.com/cranebeaker/coop-anything/blob/main/templates/game.md)).
It lives here and has not been submitted there.

| | |
|---|---|
| Engine | Unity (Mono) |
| Versions tested | none in the running game. Compiled against an `Assembly-CSharp.dll` with SHA-256 `70c1d702...0210c3` of unknown store and patch |
| Projects | [Shared Control 0.3.0](https://github.com/davidpryan/pillars-coop): shared-screen co-op, not networked co-op |
| QA level | none |
| Last updated | 2026-11-27 |

## Where things stand

There is no networked co-op for Deadfire. This project lets friends share one running copy
over a stream: the party is split between players, each remote player has their own mouse
pointer, and clicks take turns. It has never been run inside the game.

## Existing work

None found (see NOTES.md for where was searched and where was not).

## How the game works (for co-op)

Single-player Unity game with no shipped netcode found. Party selection funnels through one
method, `PartyManager.SelectPartyMember(PartyMember)`, which is what makes per-player
ownership cheap. Turn-based mode is `TacticalModeManager`.

## What we changed

- **Ownership:** a Harmony prefix on `SelectPartyMember` refuses characters the active player
  does not own. Each player's selection is remembered and restored on hand-over.
- **Remote pointers:** guests send pointer position and button state over UDP; the host draws
  a pointer per guest and replays clicks by moving the real cursor, pressing, and restoring.
- **Hardening taken from the playbook:** UDP "connection reset" switched off
  (`SIO_UDP_CONNRESET`), keep-alives instead of trusting disconnects, a bad-link test,
  direct IP kept as the base path with invites on top, game identity logged, build checked
  before patching.

## QA

- `tests/README.md` has the commands. Last results: LoopTest 38 passed / 1 skipped,
  ChaosTest 24 passed, CompatTest 38/38, installer 28 passed (fake folders, not Windows).
- In-game: an F7-panel self-test checks the selection rule on two real party members, a
  simulated guest's pointer, and one replayed click. **Not yet run by anyone.**

## How to play

See [README.md](../README.md).

## Known issues

- Untested in the game.
- One camera, one interface, one real cursor: players take turns clicking.
- Windows only for remote pointers.
- On a very bad connection some clicks are dropped (never doubled).

## Next steps

1. Run the self-test on the owner's PC and record the game identity line from the log.
2. Fix whatever it reports.
3. Run the installer once on real Windows and confirm its untested parts.
4. Decide whether networked co-op is wanted; if so, start from the playbook's research phase.
